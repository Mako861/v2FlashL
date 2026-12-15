using System.Globalization;
using System.Text;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler.Data;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.V2Flux;
using V2Flux.Core;
using V2Flux.Diagnostics;
using V2Flux.KillSwitch;

[assembly: InternalsVisibleTo("V2Flux.Tests")]

namespace V2Flux.Integration;

public sealed class V2FluxHostImpl : IV2FluxHost
{
    private const int DefaultBridgePort = 2080;
    private const int DefaultProtectPort = 2081;
    // Pre-start preview placeholders (bridge/protect reuse Default*Port). They
    // are never bound, probed or stored; they only keep the generated YAML
    // syntactically valid, and the preview header marks them as placeholders.
    private const int PreviewControllerPort = 9090;
    private const string PreIdPrefix = "v2fl-pre-";
    private const string TunDeviceName = "v2flux_tun";
    private static readonly GuardState SharedGuard = new(EgressGuardFactory.Create());
    private readonly PlanStore _planStore;
    private readonly GuardState _guard;
    private readonly Action _beginShutdown;
    private readonly Func<Task> _saveConfig;

    public V2FluxHostImpl(PlanStore? planStore = null)
        : this(planStore ?? PlanStore.Instance, SharedGuard,
            static () => CoreManager.Instance.BeginShutdown(), ConfigTextHandler.SaveConfig)
    {
    }

    internal V2FluxHostImpl(PlanStore planStore, IEgressGuard guard, Action beginShutdown, Func<Task> saveConfig)
        : this(planStore, new GuardState(guard), beginShutdown, saveConfig)
    {
    }

    private V2FluxHostImpl(PlanStore planStore, GuardState guard, Action beginShutdown, Func<Task> saveConfig)
    {
        _planStore = planStore;
        _guard = guard;
        _beginShutdown = beginShutdown;
        _saveConfig = saveConfig;
    }

    private sealed class GuardState(IEgressGuard egressGuard)
    {
        // Gate serializes OS operations. StateLock lets OFF/disarm/exit invalidate
        // pending arms *before* waiting on Gate and orders that intent with arm's dispatch.
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly object StateLock = new();
        public readonly IEgressGuard Platform = egressGuard;
        public long ArmRevision;
        public int PendingDisarms;
        public bool ShuttingDown;
        public bool KeepOnStop;
        public volatile string? Status;
    }

    private enum GuardDecision { Arm, Disabled, Cancelled }

    private IEgressGuard EgressGuard => _guard.Platform;
    private SemaphoreSlim GuardGate => _guard.Gate;

    public static Func<IReadOnlyList<string>, Task<SubscriptionMode?>>? DialogHandler { get; set; }

    /// <summary>UI hook for blocking critical error dialogs (hot-switch rollback etc.).</summary>
    public static Func<string, Task>? ErrorDialogHandler { get; set; }

    private static Config Config => ConfigTextHandler.Config;
    private static V2FluxItem Settings => Config.V2FluxItem ??= new();

    public bool IsEnabled => true;
    public bool KillSwitchEnabled
    {
        get { lock (_guard.StateLock) return Settings.KillSwitchEnabled; }
    }
    public bool IsTunOnlyMode => Settings.TunOnly;
    public bool CanStartTun => Environment.IsPrivilegedProcess || AppManager.Instance.LinuxSudoPwd.IsNotEmpty();
    public string DisplayVersion => Utils.GetDisplayVersion();
    public string UpdateVersion => Utils.GetVersionInfoFull();
    public string? ClashControllerSecret
        => _planStore.TryGetRunning(out var state) ? state.ControllerSecret : null;
    public int? ClashControllerPort
        => _planStore.TryGetRunning(out var state) ? state.ControllerPort : null;
    public int? RunningBridgePort
        => _planStore.TryGetRunning(out var state) ? state.Plan.BridgePort : null;
    public int? RunningProtectPort
        => _planStore.TryGetRunning(out var state) ? state.Plan.ProtectPort : null;
    public bool IsHardKillSwitchArmed => EgressGuard.IsArmed;
    public string? EgressGuardStatus => _guard.Status;

    public bool IsV2Flux(ProfileItem node)
        => node.PreSocksPort == V2FluxConstants.PreSocksSentinel;

    public Task<SubscriptionMode?> AskSubscriptionModeAsync(IReadOnlyList<string> urls)
        => DialogHandler?.Invoke(urls) ?? Task.FromResult<SubscriptionMode?>(SubscriptionMode.V2RayN);

    public Task ShowErrorAsync(string message)
        => ErrorDialogHandler?.Invoke(message) ?? Task.CompletedTask;

    public async Task OnCoreStartedAsync(CoreConfigContext? managedPreContext)
    {
        if (managedPreContext is null)
        {
            // A successful start of a stock/non-managed profile is a deliberate
            // user action: the hard guard is not part of stock mode and would
            // otherwise block egress for the stock core (root/TUN exceptions).
            await ClearEgressGuardAsync();
            return;
        }
        var preNode = managedPreContext.Node;
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryPromote(preNode.IndexId, preNode.Port, out var state))
                throw new InvalidOperationException("The started Mihomo pre-core does not match the prepared plan.");

            state.LoadedAtUtc = DateTimeOffset.UtcNow;
            state.MihomoReloadedAtUtc = null;
            state.MihomoHotReloaded = false;
            ClashApiManager.Instance.SetControllerSecret(state.ControllerSecret);
        }
        // A successful start means the working tunnel is back: remove any block
        // left by a previous failure/reload so traffic flows again.
        await ClearEgressGuardAsync();
        // The OS guard is armed on failure only, not during normal operation:
        // arming while the VPN is healthy risks blocking the working tunnel
        // (WFP/nftables mistakes) and is not needed - the guard's job is to
        // stop direct leaks after a core failure.
        if (!IsTunOnlyMode) return;
        Config.SystemProxyItem ??= new();
        Config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
        await SysProxyHandler.UpdateSysProxy(Config, true);
        await ConfigTextHandler.SaveConfig();
    }

    public async Task OnCoreStoppedAsync()
    {
        // Reload stops the previous pair after generating the candidate.
        // Clear only the credentials of the pair that actually ran.
        ClearRunningController();
        await ClearEgressGuardAsync(keepAfterCrash: true);
    }

    public async Task OnCoreFailedAsync(string reason)
    {
        // A crash queued before or during a disarm must not rearm the guard,
        // even if the disarm finishes before this callback acquires Gate.
        long? armRevision;
        lock (_guard.StateLock)
        {
            armRevision = _guard.PendingDisarms == 0 ? _guard.ArmRevision : null;
        }
        // Reasons are fixed internal identifiers (never raw payload data), so
        // logging a non-arm reason below is safe; callers still surface only
        // sanitized user-facing messages.
        ClearRunningController();
        // A failed/unstable start must not lock the machine offline, but it
        // must not disarm a guard that is already armed either: the user may
        // have been protected by it, and a retry that fails should stay closed.
        var armReason = string.Equals(reason, "unexpected-core-exit", StringComparison.Ordinal)
            || string.Equals(reason, "tun-lost", StringComparison.Ordinal);
        if (!armReason)
        {
            if (EgressGuard.IsArmed)
            {
            Logging.SaveLog($"V2FluxHost: {reason}: keeping already armed egress guard");
                return;
            }
            await ClearEgressGuardAsync();
            return;
        }

        await GuardGate.WaitAsync();
        try
        {
            GuardDecision decision;
            lock (_guard.StateLock) decision = GetGuardDecision(armRevision);
            if (decision == GuardDecision.Arm && !EgressGuard.IsArmed)
            {
                await ArmEgressGuardUnderGateAsync(armRevision);
            }

            lock (_guard.StateLock)
            {
                // The platform call can be asynchronous. Settings may have
                // changed during it, including via the settings dialog.
                decision = GetGuardDecision(armRevision);
                if (decision == GuardDecision.Arm)
                {
                    _guard.KeepOnStop = EgressGuard.IsArmed;
                    NoticeManager.Instance.SendMessageEx(_guard.KeepOnStop
                        ? "Hard Kill Switch: сеть заблокирована до снятия блокировки."
                        : $"Hard Kill Switch не смог включиться: {_guard.Status ?? "неизвестная ошибка"}.");
                    return;
                }
            }

            if (decision == GuardDecision.Disabled)
            {
                // Tell the user only when a hard guard was actually expected or
                // left armed. In normal soft mode ("Hard" off) a core failure
                // must not claim that a disabled Hard Kill Switch was turned off.
                var wasArmed = EgressGuard.IsArmed;
                var hardWasConfigured = Settings.KillSwitchHard;
                var result = await DisarmEgressGuardUnderGateAsync(onlyIfArmed: true);
                if (result.Success)
                {
                    if (wasArmed || hardWasConfigured)
                    {
                        NoticeManager.Instance.SendMessageEx("Hard Kill Switch выключен в настройках.");
                    }
                }
                else
                {
                    NotifyDisarmFailure(result);
                }
            }
            // Cancelled is not an arm failure. The pending OFF/exit/disarm owns cleanup.
        }
        finally
        {
            GuardGate.Release();
        }
    }

    private void ClearRunningController()
    {
        lock (_planStore.SyncRoot)
        {
            _planStore.InvalidateRunning();
            ClashApiManager.Instance.SetControllerSecret(null);
        }
    }

    public Task<RetResult> DisarmHardKillSwitchAsync() => RequestDisarmAsync();

    public async Task<RetResult> ArmTransitionGuardAsync()
    {
        if (!HardGuardEnabled())
        {
            return new RetResult(true, "Hard Kill Switch выключен.", null);
        }
        long? armRevision;
        lock (_guard.StateLock)
        {
            armRevision = _guard.PendingDisarms == 0 ? _guard.ArmRevision : null;
        }
        await GuardGate.WaitAsync();
        try
        {
            GuardDecision decision;
            lock (_guard.StateLock) decision = GetGuardDecision(armRevision);
            if (decision != GuardDecision.Arm)
            {
                // OFF/exit/disarm is already in progress: do not fight the
                // explicit user action; the transition proceeds without a
                // transition guard.
                return new RetResult(true, decision == GuardDecision.Disabled
                    ? "Hard Kill Switch выключен."
                    : "Снятие Kill Switch уже выполняется.", null);
            }
            if (!EgressGuard.IsArmed)
            {
                await ArmEgressGuardUnderGateAsync(armRevision);
            }
            lock (_guard.StateLock)
            {
                // StopPairAsync -> OnCoreStoppedAsync keeps an armed guard only
                // when KeepOnStop is set; this is what closes the TUN gap.
                _guard.KeepOnStop = EgressGuard.IsArmed;
            }
            return EgressGuard.IsArmed
                ? new RetResult(true, _guard.Status ?? "armed", null)
                : new RetResult(false, _guard.Status ?? "не удалось взвести Hard Kill Switch", null);
        }
        finally
        {
            GuardGate.Release();
        }
    }

    public async Task RecoverEgressGuardAsync()
    {
        await GuardGate.WaitAsync();
        try
        {
            // The marker survives a crash and means firewall rules may still be
            // active. Recovery failure must be visible: otherwise the user sees
            // a working client with no network and no explanation.
            var hadStaleRules = GuardMarker.Exists();
            var result = await EgressGuard.RecoverStaleAsync();
            if (result.Ok)
            {
                _guard.Status = null;
                if (hadStaleRules)
                {
                    Logging.SaveLog("v2Flux hard kill switch: stale rules from a previous run were removed");
                }
                return;
            }

            _guard.Status = $"guard recovery: {result.Message}";
            Logging.SaveLog($"v2Flux hard kill switch: {_guard.Status}");
            if (hadStaleRules)
            {
                NoticeManager.Instance.SendMessageAndEnqueue(
                    "Обнаружены правила Kill Switch от предыдущего запуска, снять их автоматически не удалось. "
                    + "Сеть может быть заблокирована. Запустите v2Flux от администратора/root и нажмите "
                    + "«Снять Kill Switch» в настройках.");
            }
        }
        catch (Exception ex)
        {
            _guard.Status = $"guard recovery: {ex.GetType().Name}";
            Logging.SaveLog($"v2Flux hard kill switch: {_guard.Status}");
            NoticeManager.Instance.SendMessageAndEnqueue(
                "Не удалось проверить остатки правил Kill Switch. Если сеть не работает, запустите v2Flux "
                + "от администратора/root и нажмите «Снять Kill Switch» в настройках.");
        }
        finally
        {
            GuardGate.Release();
        }
    }

    public Task OnAppClosingAsync() => RequestDisarmAsync(shutdown: true);

    private bool HardGuardEnabled()
    {
        var settings = Settings;
        return settings.KillSwitchEnabled && settings.KillSwitchHard;
    }

    // Called with StateLock held. Config is the source of truth because the
    // options and first-run dialogs also write these settings directly.
    private GuardDecision GetGuardDecision(long? armRevision)
        => _guard.ShuttingDown || _guard.PendingDisarms != 0 || armRevision != _guard.ArmRevision
            ? GuardDecision.Cancelled
            : HardGuardEnabled() ? GuardDecision.Arm : GuardDecision.Disabled;

    private async Task ArmEgressGuardUnderGateAsync(long? armRevision)
    {
        var options = new EgressGuardOptions(TunDeviceName, ResolveMihomoPath() ?? string.Empty,
            AllowLan: true, AllowDhcp: true);
        try
        {
            Task<EgressGuardResult> arm;
            lock (_guard.StateLock)
            {
                // This check and dispatch are ordered with OFF/exit/disarm.
                if (GetGuardDecision(armRevision) != GuardDecision.Arm) return;
                arm = EgressGuard.ArmAsync(options);
            }
            var result = await arm;
            _guard.Status = result.Ok && EgressGuard.IsArmed
                ? $"{EgressGuard.PlatformName}: armed"
                : $"guard error: {result.Message}";
        }
        catch (Exception ex)
        {
            _guard.Status = $"guard error: {ex.GetType().Name}";
        }
        Logging.SaveLog($"v2Flux hard kill switch: {_guard.Status}");
    }

    private async Task ClearEgressGuardAsync(bool keepAfterCrash = false)
    {
        await GuardGate.WaitAsync();
        try
        {
            lock (_guard.StateLock)
            {
                if (keepAfterCrash && _guard.KeepOnStop && GetGuardDecision(_guard.ArmRevision) == GuardDecision.Arm)
                    return;
            }
            var result = await DisarmEgressGuardUnderGateAsync(onlyIfArmed: true);
            if (!result.Success) NotifyDisarmFailure(result);
        }
        finally
        {
            GuardGate.Release();
        }
    }

    private async Task<RetResult> RequestDisarmAsync(bool turnOff = false, bool shutdown = false)
    {
        lock (_guard.StateLock)
        {
            if (turnOff)
            {
                var settings = Settings;
                settings.KillSwitchEnabled = false;
                settings.KillSwitchPausedUntil = null;
            }
            _guard.ShuttingDown |= shutdown;
            _guard.ArmRevision++;
            _guard.PendingDisarms++;
        }
        try
        {
            if (shutdown) _beginShutdown();
            await GuardGate.WaitAsync();
            try
            {
                var wasArmed = EgressGuard.IsArmed;
                var result = await DisarmEgressGuardUnderGateAsync();
                if (!result.Success && (shutdown || turnOff))
                {
                    NotifyDisarmFailure(result);
                }
                else if (shutdown && wasArmed && result.Success)
                {
                    NoticeManager.Instance.SendMessageEx("Kill Switch снят. После закрытия v2Flux трафик пойдёт через сеть пользователя.");
                }
                return result;
            }
            finally
            {
                GuardGate.Release();
            }
        }
        finally
        {
            lock (_guard.StateLock) _guard.PendingDisarms--;
        }
    }

    private async Task<RetResult> DisarmEgressGuardUnderGateAsync(bool onlyIfArmed = false)
    {
        // A failed cleanup must remain eligible for retry on stop/shutdown.
        // IsArmed remains the platform's report of the actual firewall state.
        lock (_guard.StateLock) _guard.KeepOnStop = false;
        if (onlyIfArmed && !EgressGuard.IsArmed)
        {
            return new RetResult(true, "Kill Switch не активен.", null);
        }
        try
        {
            var result = await EgressGuard.DisarmAsync();
            if (result.Ok && !EgressGuard.IsArmed)
            {
                _guard.Status = null;
                return new RetResult(true, "Kill Switch снят.", null);
            }
            _guard.Status = result.Ok ? "guard disarm: still armed" : $"guard disarm: {result.Message}";
        }
        catch (Exception ex)
        {
            _guard.Status = $"guard disarm: {ex.GetType().Name}";
        }
        Logging.SaveLog($"v2Flux hard kill switch: {_guard.Status}");
        return new RetResult(false, _guard.Status, null);
    }

    private static void NotifyDisarmFailure(RetResult result)
        => NoticeManager.Instance.SendMessageEx($"Не удалось снять Hard Kill Switch: {result.Msg}. Сеть может оставаться заблокированной.");

    private static string? ResolveMihomoPath()
    {
        try
        {
            var info = CoreInfoManager.Instance.GetCoreInfo(ECoreType.mihomo);
            foreach (var name in info?.CoreExes ?? [])
            {
                var path = Utils.GetBinPath(Utils.GetExeName(name), ECoreType.mihomo.ToString());
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }
        catch
        {
            // ignored: guard refuses to arm without the exact Mihomo path
        }
        return null;
    }

    public async Task SetKillSwitchAsync(bool enabled)
    {
        if (!enabled)
        {
            await RequestDisarmAsync(turnOff: true);
        }
        else
        {
            lock (_guard.StateLock)
            {
                var settings = Settings;
                settings.KillSwitchEnabled = true;
                settings.KillSwitchPausedUntil = null;
            }
        }
        await _saveConfig();
    }

    public Task<RetResult> ExportDiagnosticLogAsync() => DiagnosticLogService.ExportAsync();

    public ProfileItem? CreateTunPreCore(ProfileItem node, Config config)
    {
        if (!IsV2Flux(node))
        {
            return null;
        }
        // Do not mutate the live TUN setting here. The UI preflight acquires
        // privileges first; CoreManager rejects a managed start without them.
        var bridgePort = Utils.GetFreePort(DefaultBridgePort);
        var protectPort = Utils.GetFreePort(DefaultProtectPort);
        if (protectPort == bridgePort)
        {
            protectPort = GetDistinctFreePort(bridgePort);
        }

        var plan = new BridgePlan(
            bridgePort,
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"),
            protectPort,
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            string.Empty,
            string.Empty,
            string.Empty);
        // Keep the controller secret stable for the duration of one app run:
        // Mihomo's controller ignores a changed secret on hot reload, and the
        // profile hot-switch relies on the same auth before/after promotion.
        var controllerSecret = _planStore.TryGetRunning(out var running) && !string.IsNullOrWhiteSpace(running.ControllerSecret)
            ? running.ControllerSecret
            : NewControllerSecret();
        var state = new PlanState { Plan = plan, ControllerSecret = controllerSecret, ProfileName = node.Remarks };
        var preId = PreIdPrefix + Guid.NewGuid().ToString("N");
        _planStore.Set(node.IndexId, preId, state);

        return new ProfileItem
        {
            IndexId = preId,
            CoreType = ECoreType.mihomo,
            ConfigType = EConfigType.SOCKS,
            Address = Global.Loopback,
            Port = bridgePort,
            Remarks = "v2Flux TUN"
        };
    }

    public RetResult GenerateAdaptedXrayConfig(ProfileItem node, string fileName)
    {
        lock (_planStore.SyncRoot) return Adapt(node);
    }

    private RetResult Adapt(ProfileItem node)
    {
        try
        {
            if (!IsV2Flux(node))
            {
                return Failure("Profile is not managed by v2Flux.");
            }
            if (!_planStore.TryGet(node.IndexId, out var state))
            {
                return Failure("v2Flux runtime plan was not initialized.");
            }

            state.IsAdapted = false;
            var sourcePath = ResolveSourcePath(node.Address);
            if (!File.Exists(sourcePath))
            {
                return Failure("v2Flux source configuration was not found.");
            }

            var item = XrayPayloadParser.Parse(File.ReadAllText(sourcePath)).FirstOrDefault()
                ?? throw new InvalidOperationException("Xray payload has no configurations.");
            var key = Convert.FromBase64String(state.Plan.ProtectKeyBase64);
            var adapted = XrayConfigAdapter.Adapt(item.Source, new AdapterOptions(
                state.Plan.BridgePort,
                state.Plan.BridgeUser,
                state.Plan.BridgePass,
                state.Plan.ProtectPort,
                key,
                item.SourceHash));
            state.Plan = adapted.Plan;
            var (converted, serverDomains) = ConvertRouting(item.Source, item, adapted.Plan, adapted.OutboundProtocols);
            state.Converted = converted;
            var warningCount = adapted.Warnings.Count + item.Warnings.Count;
            if (warningCount > 0) Logging.SaveLog($"v2Flux adaptation warnings: {warningCount}");
            if (state.Converted.Report.Incomplete)
            {
                Logging.SaveLog($"v2Flux routing conversion incomplete: skipped={state.Converted.Report.Skipped.Count}");
            }
            state.ServerDomainsOrIps = serverDomains;
            state.IsAdapted = true;
            var json = adapted.Config.ToJsonString();
            state.AdaptedXrayJson = json;
            ArchiveConfig("config", json, state.Plan.SourceHash);

            return new RetResult(true, "v2Flux Xray configuration generated.", json);
        }
        catch (Exception ex)
        {
            LogFailure(nameof(GenerateAdaptedXrayConfig), ex);
            return Failure("Failed to generate v2Flux Xray configuration.");
        }
    }

    /// <summary>
    /// Converts the source routing rules and server domains exactly like the
    /// running plan does, without reading or writing any plan state. Shared by
    /// adaptation and the pre-start preview so both stay semantically identical.
    /// </summary>
    private static (ConvertedRules Converted, List<string> ServerDomains) ConvertRouting(
        JsonObject source, XrayPayloadItem item, BridgePlan plan, IReadOnlyDictionary<string, string> outboundProtocols)
    {
        // Xray's JSON decoder accepts case-insensitive property aliases; read
        // routing/inbounds/domainStrategy/script through a case-insensitive
        // lookup so `Rules`/`DomainStrategy`/`Inbounds`/`Tag` cannot silently
        // turn a live rule into a "dead" informational skip.
        var routing = PropertyIgnoreCase(source, "routing") as JsonObject;
        var routingRules = PropertyIgnoreCase(routing, "rules") as JsonArray ?? new JsonArray();
        var converted = XrayRuleConverter.Convert(routingRules, plan.MainTag,
            MihomoConfigGenerator.ProxyName, outboundProtocols, item.UserRulesMarker,
            sourceInboundTags: CollectSourceInboundTags(source),
            domainStrategy: JsonSupport.StrictString(PropertyIgnoreCase(routing, "domainStrategy")),
            routingScriptPresent: HasRoutingScript(routing));
        return (converted, CollectServerDomainsOrIps(source));
    }

    public RetResult GenerateMihomoConfig(CoreConfigContext preContext, string fileName)
    {
        lock (_planStore.SyncRoot) return GeneratePre(preContext);
    }

    /// <summary>
    /// Builds the TUN settings for Mihomo from the v2RayN TUN options. Kept in
    /// one place so preview, start and hot-reload produce identical settings.
    /// </summary>
    internal static TunSettings BuildTunSettings(TunModeItem? item)
    {
        item ??= new TunModeItem();
        var rawDnsMode = item.DnsMode?.Trim().ToLowerInvariant();
        // v2Flux always captures DNS inside TUN. On Windows the port-53 WFP
        // block is installed only for auto-route + strict-route + dns-mode
        // hijack; without all three, the system resolver (usually the router
        // on a LAN route) or hardcoded LAN resolvers can leak outside the
        // tunnel. Route exclusions are ignored for the same reason: an
        // excluded DNS server would bypass the TUN policy route on Linux.
        // Enhanced DNS mode is separate; legacy redir-host is still honoured.
        var enhancedMode = rawDnsMode is "redir-host" or "redir_host" ? "redir-host" : "fake-ip";
        return new TunSettings(
            Stack: string.IsNullOrWhiteSpace(item.Stack) ? "mixed" : item.Stack,
            StrictRoute: true,
            Mtu: item.Mtu > 0 ? item.Mtu : 9000,
            DnsMode: enhancedMode,
            RouteExcludeAddress: null,
            AutoRoute: true,
            IPv6: item.EnableIPv6Address,
            TunDnsMode: "hijack");
    }

    private static string TunFingerprint(TunSettings tun)
        => string.Join('|',
            tun.Stack, tun.StrictRoute, tun.Mtu, tun.DnsMode, tun.TunDnsMode ?? string.Empty,
            tun.RouteExcludeAddress is null ? string.Empty : string.Join(",", tun.RouteExcludeAddress),
            tun.Device, tun.FakeIpRange, tun.AutoRoute, tun.IPv6);

    private static string ResolveXrayProcessPath()
    {
        var xrayExecutable = Utils.GetExeName("xray");
        var xrayProcessPath = Utils.GetBinPath(xrayExecutable, ECoreType.Xray.ToString());
        return File.Exists(xrayProcessPath) ? xrayProcessPath : xrayExecutable;
    }

    private static MihomoMode ResolveRunningMode(Config app, PlanState state)
    {
        var configured = app.V2FluxItem?.RoutingMode?.ToLowerInvariant();
        if (configured == "global") return MihomoMode.Global;
        if (configured is "rule" or "rules") return MihomoMode.Rule;
        return Enum.TryParse<MihomoMode>(state.Mode, ignoreCase: true, out var running) ? running : MihomoMode.Rule;
    }

    /// <summary>
    /// Applies rules / routing mode to the running Mihomo via its controller API
    /// without stopping the cores or recreating TUN. Fails when TUN settings
    /// changed or no managed plan is running, so callers can do a full reload.
    /// </summary>
    public bool IsRunningTunCompatible(CoreConfigContext? preContext)
    {
        if (preContext is null) return false;
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var state)) return false;
            var tun = BuildTunSettings(preContext.AppConfig?.TunModeItem ?? Config.TunModeItem);
            return string.Equals(TunFingerprint(tun), state.TunFingerprint, StringComparison.Ordinal);
        }
    }

    public async Task<RetResult> TryHotReloadConfigAsync()
    {
        string yaml;
        PlanState? state;
        string? semanticHash = null;
        var appliedMode = MihomoMode.Rule;
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out state))
            {
                return new RetResult(false, "Managed-профиль не запущен.", null);
            }
            if (string.IsNullOrEmpty(state.ControllerSecret) || state.ControllerPort <= 0)
            {
                return new RetResult(false, "Controller Mihomo недоступен.", null);
            }
            var app = Config;
            var tun = BuildTunSettings(app.TunModeItem);
            if (!string.Equals(TunFingerprint(tun), state.TunFingerprint, StringComparison.Ordinal))
            {
                return new RetResult(false, "Настройки TUN изменились — требуется полный перезапуск.", null);
            }
            var mode = ResolveRunningMode(app, state);
            var userRules = UserRuleTextParser.Parse(app.V2FluxItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
            var globalRules = UserRuleTextParser.Parse(app.V2FluxItem?.GlobalRulesText, MihomoConfigGenerator.ProxyName);
            var xrayProcessPath = ResolveXrayProcessPath();
            try
            {
                yaml = MihomoConfigGenerator.Generate(new MihomoGenerationInput(
                    state.Plan,
                    state.Converted,
                    userRules,
                    mode,
                    tun,
                    state.ServerDomainsOrIps,
                    state.ControllerPort,
                    xrayProcessPath,
                    state.ControllerSecret,
                    GlobalUserRules: globalRules));
                semanticHash = ComputeSemanticHash(state, mode, tun, xrayProcessPath, userRules, globalRules);
                appliedMode = mode;
            }
            catch (Exception ex)
            {
                LogFailure(nameof(TryHotReloadConfigAsync), ex);
                return Failure("Не удалось собрать конфигурацию Mihomo для горячей перезагрузки.");
            }
        }

        // If the running plan changed while the YAML was being generated, do not
        // send an old-plan config to the new (or stopped) controller.
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var current) || !ReferenceEquals(current, state))
            {
                return new RetResult(false, "План изменился во время подготовки hot-reload; повторите сохранение.", null);
            }
        }
        var result = await ClashApiManager.Instance.ReloadConfig(yaml);
        if (result.Success)
        {
            lock (_planStore.SyncRoot)
            {
                // Only record the snapshot on the exact plan it was generated
                // for; a concurrent profile switch may have replaced running.
                if (_planStore.TryGetRunning(out var running) && ReferenceEquals(running, state) && running.ControllerPort > 0)
                {
                    running.Mode = appliedMode.ToString();
                    // The on-disk configPre.json is not rewritten by PUT /configs;
                    // keep the exact hot-reloaded YAML for the "loaded config" view.
                    running.GeneratedMihomoYaml = yaml;
                    running.MihomoHotReloaded = true;
                    running.MihomoReloadedAtUtc = DateTimeOffset.UtcNow;
                    running.ConfigSemanticHash = semanticHash ?? running.ConfigSemanticHash;
                }
            }
            Logging.SaveLog($"v2Flux hot reload applied (mode={Config.V2FluxItem?.RoutingMode ?? "unchanged"})");
        }
        return result;
    }

    public string? GetRunningMihomoYaml()
    {
        lock (_planStore.SyncRoot)
        {
            return _planStore.TryGetRunning(out var state) ? state.GeneratedMihomoYaml : null;
        }
    }

    public void OnHotSwitchRolledBack()
    {
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var state)) return;
            // The old pair was just restored/reloaded; both configs are current
            // again and the old "hot-reloaded" marker must not linger.
            state.LoadedAtUtc = DateTimeOffset.UtcNow;
            state.MihomoReloadedAtUtc = null;
            state.MihomoHotReloaded = false;
        }
    }

    public bool IsCandidateRedundant(ProfileItem preNode)
    {
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var running) || string.IsNullOrEmpty(running.ConfigSemanticHash))
            {
                return false;
            }
            if (!_planStore.TryGet(preNode.IndexId, out var candidate)
                && !_planStore.TryGet(preNode.Port, out candidate))
            {
                return false;
            }
            return !string.IsNullOrEmpty(candidate.ConfigSemanticHash)
                && string.Equals(running.ConfigSemanticHash, candidate.ConfigSemanticHash, StringComparison.Ordinal)
                && string.Equals(running.Plan.SourceHash, candidate.Plan.SourceHash, StringComparison.Ordinal);
        }
    }

    public void DiscardCandidate(ProfileItem preNode)
    {
        lock (_planStore.SyncRoot)
        {
            _planStore.DiscardCandidate(preNode.IndexId, preNode.Port);
        }
    }

    public string? BuildPreviewMihomoConfig(string? userRulesText)
        => BuildPreviewMihomoConfig(userRulesText, globalRulesText: null);

    /// <summary>
    /// Pre-start preview for the supplied managed profile. The source is read
    /// and converted in memory only: PlanStore, archive, runtime files, ports
    /// and the running pair are never touched. Ports and bridge/protect/
    /// controller credentials are placeholders (the YAML header says so) and
    /// all secrets are masked before returning.
    /// </summary>
    public string? BuildPreviewMihomoConfig(ProfileItem node, string? userRulesText = null, string? globalRulesText = null)
    {
        try
        {
            if (node is null || !IsV2Flux(node) || string.IsNullOrWhiteSpace(node.Address))
            {
                return null;
            }
            var sourcePath = ResolveSourcePath(node.Address);
            if (!File.Exists(sourcePath))
            {
                return null;
            }
            var item = XrayPayloadParser.Parse(File.ReadAllText(sourcePath)).FirstOrDefault();
            if (item is null)
            {
                return null;
            }

            var (bridgePort, protectPort, controllerPort) = ResolvePreviewPorts();
            var adapted = XrayConfigAdapter.Adapt(item.Source, new AdapterOptions(
                bridgePort,
                "preview-" + Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"),
                protectPort,
                RandomNumberGenerator.GetBytes(16),
                item.SourceHash));
            var (converted, serverDomains) = ConvertRouting(item.Source, item, adapted.Plan, adapted.OutboundProtocols);
            var profileName = string.IsNullOrWhiteSpace(node.Remarks) ? item.Remarks : node.Remarks;
            return BuildPreviewConfig(adapted.Plan, converted, serverDomains, profileName,
                beforeStart: true, controllerPort, NewControllerSecret(), Config, userRulesText, globalRulesText);
        }
        catch (Exception ex)
        {
            LogFailure(nameof(BuildPreviewMihomoConfig), ex);
            return null;
        }
    }

    public string? BuildPreviewMihomoConfig(string? userRulesText, string? globalRulesText)
    {
        lock (_planStore.SyncRoot)
        {
            try
            {
                if (!_planStore.TryGetRunning(out var state))
                {
                    return null;
                }
                return BuildPreviewConfig(state.Plan, state.Converted, state.ServerDomainsOrIps,
                    state.ProfileName, beforeStart: false, state.ControllerPort, state.ControllerSecret,
                    Config, userRulesText, globalRulesText);
            }
            catch (Exception ex)
            {
                LogFailure(nameof(BuildPreviewMihomoConfig), ex);
                return null;
            }
        }
    }

    private static MihomoMode ResolvePreviewMode(Config app, string? globalRulesText)
        // A Global editor preview shows the Global mode even if Rule is currently active.
        => globalRulesText is not null || string.Equals(app.V2FluxItem?.RoutingMode, "global", StringComparison.OrdinalIgnoreCase)
            ? MihomoMode.Global
            : MihomoMode.Rule;

    /// <summary>
    /// Chooses preview-only placeholder ports. Nothing is bound, probed or
    /// stored; when a managed pair is running the placeholders are shifted so
    /// the preview cannot be mistaken for the live configuration.
    /// </summary>
    private (int BridgePort, int ProtectPort, int ControllerPort) ResolvePreviewPorts()
    {
        var reserved = new HashSet<int>();
        if (_planStore.TryGetRunning(out var running))
        {
            reserved.Add(running.Plan.BridgePort);
            reserved.Add(running.Plan.ProtectPort);
            if (running.ControllerPort > 0) reserved.Add(running.ControllerPort);
        }
        var bridge = DefaultBridgePort;
        while (reserved.Contains(bridge)) bridge++;
        var protect = DefaultProtectPort;
        while (reserved.Contains(protect) || protect == bridge) protect++;
        var controller = PreviewControllerPort;
        while (reserved.Contains(controller) || controller == bridge || controller == protect) controller++;
        return (bridge, protect, controller);
    }

    /// <summary>
    /// Builds the preview document shared by the running and pre-start paths:
    /// same mode/user/global-rule semantics and the same conversion notes. Only
    /// the header differs so the pre-start preview clearly says that ports and
    /// credentials are placeholders.
    /// </summary>
    private static string BuildPreviewConfig(
        BridgePlan plan,
        ConvertedRules converted,
        IReadOnlyList<string> serverDomains,
        string? profileName,
        bool beforeStart,
        int controllerPort,
        string? controllerSecret,
        Config app,
        string? userRulesText,
        string? globalRulesText)
    {
        var tun = BuildTunSettings(app.TunModeItem);
        var xrayProcessPath = ResolveXrayProcessPath();
        var mode = ResolvePreviewMode(app, globalRulesText);
        var rules = UserRuleTextParser.Parse(userRulesText ?? app.V2FluxItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
        var globalRules = UserRuleTextParser.Parse(globalRulesText ?? app.V2FluxItem?.GlobalRulesText, MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new MihomoGenerationInput(
            plan,
            converted,
            rules,
            mode,
            tun,
            serverDomains,
            controllerPort,
            xrayProcessPath,
            controllerSecret,
            GlobalUserRules: globalRules));
        var headerLines = new List<string>();
        if (beforeStart)
        {
            headerLines.Add("# v2Flux preview config before start: the managed profile is not running yet");
            headerLines.Add("# ports and bridge/protect/controller credentials below are placeholders and will be assigned at start");
            if (!string.IsNullOrWhiteSpace(profileName))
                headerLines.Add($"# profile: {CommentLine(profileName)}");
            headerLines.Add($"# placeholder ports: bridge={plan.BridgePort}, protect={plan.ProtectPort}, controller={controllerPort}");
            headerLines.Add("# secrets are masked below as '***'");
        }
        else
        {
            headerLines.Add("# v2Flux preview config: what will be applied (not the currently loaded config)");
        }
        headerLines.Add($"# mode: {mode}");
        headerLines.Add(BuildConversionHeader(converted, mode.ToString()));
        headerLines.Add($"# user-rules: {rules.Count(x => x.Enabled)}");
        foreach (var skipped in converted.Report.Skipped)
            headerLines.Add($"# skip: {CommentLine(skipped)}");
        foreach (var warning in converted.Report.Warnings)
            headerLines.Add($"# warning: {CommentLine(warning)}");
        headerLines.Add(string.Empty);
        return string.Join('\n', headerLines) + MaskSecrets(yaml);
    }


    public LoadedCoreConfig? GetLoadedMihomoConfig()
    {
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var state))
            {
                // A failed hot-switch can invalidate the in-memory plan while the
                // old Mihomo/TUN pair is still alive. Never leave the user without
                // any way to inspect the configuration: fall back to the runtime
                // file and say clearly that it may be stale after a hot-reload.
                if (!CoreManager.Instance.IsManagedCoreRunning) return null;
                var fallbackPath = Utils.GetBinConfigPath(Global.CorePreConfigFileName);
                if (!File.Exists(fallbackPath)) return null;
                return new LoadedCoreConfig(
                    "Mihomo",
                    MaskSecrets(File.ReadAllText(fallbackPath)),
                    "файл конфигурации (снимок в памяти недоступен)",
                    new DateTimeOffset(File.GetLastWriteTimeUtc(fallbackPath), TimeSpan.Zero),
                    null,
                    [
                        "Снимок конфигурации в памяти недоступен; показан файл configPre.json с диска. После hot-reload он может быть устаревшим.",
                        "Секреты (пароли, ключи, controller secret) в показе скрыты."
                    ],
                    fallbackPath,
                    null,
                    null,
                    false);
            }
            var yaml = state.GeneratedMihomoYaml;
            var capturedAt = state.MihomoReloadedAtUtc ?? state.LoadedAtUtc;
            if (string.IsNullOrWhiteSpace(yaml))
            {
                var path = Utils.GetBinConfigPath(Global.CorePreConfigFileName);
                if (!File.Exists(path)) return null;
                yaml = File.ReadAllText(path);
                capturedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            var notes = new List<string>
            {
                state.MihomoHotReloaded
                    ? "Mihomo получил этот конфиг последним hot-reload (PUT /configs); TUN не пересоздавался."
                    : "Это конфигурация, с которой Mihomo запущен (или на которую переключён) в текущей managed-паре.",
                "Секреты (пароли, ключи, controller secret) в показе скрыты.",
            };
            notes.AddRange(BuildConversionNotes(state.Converted, state.Mode));
            return new LoadedCoreConfig(
                "Mihomo",
                MaskSecrets(yaml),
                BuildConfigOrigin(state),
                capturedAt,
                state.Mode,
                notes,
                Utils.GetBinConfigPath(Global.CorePreConfigFileName),
                state.ProfileName,
                PlanHash(state),
                state.MihomoHotReloaded);
        }
    }

    public LoadedCoreConfig? GetLoadedXrayConfig()
    {
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryGetRunning(out var state))
            {
                if (!CoreManager.Instance.IsManagedCoreRunning) return null;
                var fallbackPath = Utils.GetBinConfigPath(Global.CoreConfigFileName);
                if (!File.Exists(fallbackPath)) return null;
                var fallbackJson = FormatMaskedJson(File.ReadAllText(fallbackPath));
                if (fallbackJson is null) return null;
                return new LoadedCoreConfig(
                    "Xray",
                    fallbackJson,
                    "файл конфигурации (снимок в памяти недоступен)",
                    new DateTimeOffset(File.GetLastWriteTimeUtc(fallbackPath), TimeSpan.Zero),
                    null,
                    [
                        "Снимок конфигурации в памяти недоступен; показан файл config.json с диска.",
                        "Секреты (пароли, ключи, UUID) в показе скрыты."
                    ],
                    fallbackPath,
                    null,
                    null,
                    false);
            }
            var json = state.AdaptedXrayJson;
            // Xray is not restarted by a rules hot-reload; use the pair load time.
            var capturedAt = state.LoadedAtUtc;
            if (string.IsNullOrWhiteSpace(json))
            {
                var path = Utils.GetBinConfigPath(Global.CoreConfigFileName);
                if (!File.Exists(path)) return null;
                json = File.ReadAllText(path);
                capturedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            var formatted = FormatMaskedJson(json);
            if (formatted is null) return null;
            var notes = new List<string>
            {
                "Это адаптированный конфиг, с которым запущен Xray: входящие TUN/SOCKS/HTTP заменены локальным SOCKS-мостом v2fl-bridge, routing сведён к одному правилу «мост → основной outbound».",
                "Правила из Xray routing перенесены в Mihomo в режиме Rules; в Global подписочные правила не выводятся, при неполной конверсии действует fail-safe (часть правил/финал → Xray). Они видны в загруженном конфиге Mihomo и в предпросмотре.",
                "Секреты (пароли, ключи, UUID) в показе скрыты.",
            };
            return new LoadedCoreConfig(
                "Xray",
                formatted,
                BuildConfigOrigin(state),
                capturedAt,
                state.Mode,
                notes,
                Utils.GetBinConfigPath(Global.CoreConfigFileName),
                state.ProfileName,
                PlanHash(state),
                false);
        }
    }

    private static string? PlanHash(PlanState state)
        => state.Plan.SourceHash is { Length: >= 8 } hash ? hash[..8] : state.Plan.SourceHash;

    private static string BuildConfigOrigin(PlanState state)
    {
        var profile = string.IsNullOrWhiteSpace(state.ProfileName) ? "managed-профиль" : $"профиль «{state.ProfileName}»";
        var plan = PlanHash(state) is { Length: > 0 } hash ? $" · план {hash}" : string.Empty;
        return $"{profile}{plan}";
    }

    private static string BuildConversionHeader(ConvertedRules converted, string? mode = null)
    {
        var emitted = converted.Lines.Count(line => line.Length > 0 && !line.StartsWith('#'));
        var applied = string.Equals(mode, "Global", StringComparison.OrdinalIgnoreCase) ? 0 : emitted;
        var globalNote = string.Equals(mode, "Global", StringComparison.OrdinalIgnoreCase)
            ? $" (Global mode: {emitted} subscription lines not emitted)"
            : string.Empty;
        return $"# subscription-rules: {applied} lines{globalNote}, skipped={converted.Report.Skipped.Count}, warnings={converted.Report.Warnings.Count}, incomplete={converted.Report.Incomplete.ToString().ToLowerInvariant()}";
    }

    private static IReadOnlyList<string> BuildConversionNotes(ConvertedRules converted, string? mode = null)
    {
        var report = converted.Report;
        var emitted = converted.Lines.Count(line => line.Length > 0 && !line.StartsWith('#'));
        var status = report.Incomplete
            ? "неполная (fail-safe: финал → Xray; поздние правила подписки не применены)"
            : "полная";
        var notes = new List<string>();
        if (string.Equals(mode, "Global", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add($"Режим Global: правила подписки ({emitted} строк) в Mihomo не выводятся; применены правила перед Global. Конверсия в плане: {status}.");
        }
        else
        {
            notes.Add($"Правила из Xray routing → Mihomo: {emitted} строк правил; пропущено правил: {report.Skipped.Count}; конверсия {status}.");
        }
        foreach (var skipped in report.Skipped) notes.Add($"Пропуск: {CommentLine(skipped)}");
        foreach (var warning in report.Warnings) notes.Add($"Предупреждение: {CommentLine(warning)}");
        return notes;
    }

    private static string CommentLine(string text)
        => new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static string? FormatMaskedJson(string raw)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is null) return null;
            MaskSecretsInJson(node, keyContext: false, idContext: false, headersContext: false);
            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Never fall back to raw text: it may contain credentials.
            Logging.SaveLog($"v2Flux loaded Xray config: {ex.GetType().Name}");
            return null;
        }
    }

    private static void MaskSecretsInJson(JsonNode? node, bool keyContext, bool idContext, bool headersContext)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj.ToList())
                {
                    var name = pair.Key.ToLowerInvariant();
                    // HTTP/WS/XHTTP header maps may carry Authorization, Cookie,
                    // X-Api-Key and other credentials under arbitrary header names;
                    // mask every value under a `headers` object.
                    if (headersContext)
                    {
                        obj[pair.Key] = MaskJsonValue(pair.Value);
                        continue;
                    }
                    var isSecret = name is "password" or "pass" or "user" or "username" or "secret"
                        or "privatekey" or "private-key" or "publickey" or "public-key" or "auth" or "psk"
                        or "secretkey" or "presharedkey" or "shortid" or "uuid"
                        || (keyContext && name is "key")
                        || (idContext && name == "id");
                    if (isSecret)
                    {
                        obj[pair.Key] = MaskJsonValue(pair.Value);
                        continue;
                    }
                    MaskSecretsInJson(pair.Value,
                        keyContext || name is "settings" or "users" or "ss" or "wireguard" or "certificates",
                        idContext || name is "settings" or "users" or "vnext" or "clients",
                        headersContext: name == "headers");
                }
                break;
            case JsonArray array:
                foreach (var item in array) MaskSecretsInJson(item, keyContext, idContext, headersContext);
                break;
        }
    }

    private static JsonNode MaskJsonValue(JsonNode? value)
    {
        if (value is JsonArray array)
        {
            var masked = new JsonArray();
            foreach (var item in array) masked.Add(item is JsonValue ? "***" : MaskJsonValue(item));
            return masked;
        }
        return JsonValue.Create("***")!;
    }

    private RetResult GeneratePre(CoreConfigContext preContext)
    {
        try
        {
            var node = preContext.Node;
            var found = string.IsNullOrEmpty(node.IndexId) ? _planStore.TryGet(node.Port, out var state) : _planStore.TryGet(node.IndexId, out state);
            if (!found || !state.IsAdapted || node.Port != state.Plan.BridgePort)
            {
                return Failure("v2Flux runtime plan was not found for the Mihomo pre-core.");
            }

            // v2RayN UI exposes Default/disabled/native/hijack; Mihomo only
            // understands fake-ip/redir-host. Default to fake-ip for all modes
            // that do not explicitly request redir-host.
            var tun = BuildTunSettings(preContext.AppConfig.TunModeItem);
            var xrayProcessPath = ResolveXrayProcessPath();
            var mode = ResolveMode(preContext);
            var userRules = UserRuleTextParser.Parse(preContext.AppConfig.V2FluxItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
            var globalRules = UserRuleTextParser.Parse(preContext.AppConfig.V2FluxItem?.GlobalRulesText, MihomoConfigGenerator.ProxyName);
            // The current Mihomo may still own this port. Never bind it while
            // preparing a candidate; publish the credentials only on start.
            var controllerPort = _planStore.TryGetRunning(out var running)
                ? running.ControllerPort
                : GetControllerPort(preContext.AppConfig);
            var input = new MihomoGenerationInput(
                state.Plan,
                state.Converted,
                userRules,
                mode,
                tun,
                state.ServerDomainsOrIps,
                controllerPort,
                xrayProcessPath,
                state.ControllerSecret,
                GlobalUserRules: globalRules);
            var yaml = MihomoConfigGenerator.Generate(input);
            var emittedRuleLines = state.Converted.Lines.Count(line => line.Length > 0 && !line.StartsWith('#'));
            var header = string.Join('\n',
                "# v2Flux generated config",
                $"# mode: {mode}",
                $"# routing: {preContext.RoutingItem?.Remarks ?? "unknown"}",
                $"# subscription-rules: {emittedRuleLines} lines",
                $"# skipped-rules: {state.Converted.Report.Skipped.Count}",
                $"# warnings: {state.Converted.Report.Warnings.Count}",
                $"# incomplete: {state.Converted.Report.Incomplete.ToString().ToLowerInvariant()}",
                $"# user-rules: {userRules.Count(x => x.Enabled)}",
                string.Empty);
            yaml = header + yaml;
            state.GeneratedMihomoYaml = yaml;
            state.MihomoHotReloaded = false;
            ArchiveConfig("configPre", yaml, state.Plan.SourceHash);
            state.ControllerPort = controllerPort;
            state.TunFingerprint = TunFingerprint(tun);
            state.Mode = mode.ToString();
            state.ConfigSemanticHash = ComputeSemanticHash(state, mode, tun, xrayProcessPath, userRules, globalRules);
            _planStore.MarkPrepared(state);
            return new RetResult(true, "v2Flux Mihomo configuration generated.", yaml);
        }
        catch (Exception ex)
        {
            LogFailure(nameof(GenerateMihomoConfig), ex);
            return Failure("Failed to generate v2Flux Mihomo configuration.");
        }
    }

    private static MihomoMode ResolveMode(CoreConfigContext preContext)
    {
        // The v2Flux routing selector (Global/Rules) is authoritative. The
        // v2RayN routing item is only a fallback for old configs.
        var configured = preContext.AppConfig.V2FluxItem?.RoutingMode?.ToLowerInvariant();
        if (configured == "global")
        {
            return MihomoMode.Global;
        }
        if (configured == "rule" || configured == "rules")
        {
            return MihomoMode.Rule;
        }

        var routing = preContext.RoutingItem;
        if (routing?.Remarks?.Contains("Global", StringComparison.OrdinalIgnoreCase) == true
            || (routing is not null && routing.RuleNum == 0 && string.IsNullOrWhiteSpace(routing.RuleSet)))
        {
            return MihomoMode.Global;
        }
        return MihomoMode.Rule;
    }

    private const UnixFileMode ArchiveFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string ArchiveReadme = "v2Flux generated configs (last 10 per kind).\r\nsecrets masked; raw runtime configs are not stored\r\n";
    private static int _archiveWindowsModeLogged;

    private static void ArchiveConfig(string kind, string content, string sourceHash)
    {
        try
        {
            var dir = Path.Combine(Utils.GetBinConfigPath(), "v2flux-archive");
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref _archiveWindowsModeLogged, 1) == 0)
                Logging.SaveLog("v2Flux archive: using inherited Windows ACLs.");
            TrySetArchiveMode(dir, ArchiveFileMode | UnixFileMode.UserExecute);
            var readme = Path.Combine(dir, "README.txt");
            if (!File.Exists(readme) || File.ReadAllText(readme) != ArchiveReadme)
            {
                // Older versions wrote raw copies for both cores, including latest-*.
                SanitizeLegacyArchive(dir, "config", "json");
                SanitizeLegacyArchive(dir, "configPre", "yaml");
                WriteArchiveFile(readme, ArchiveReadme);
            }
            else
            {
                TrySetArchiveMode(readme, ArchiveFileMode);
            }

            var sanitized = SanitizeArchiveContent(kind, content);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var suffix = sourceHash.Length >= 8 ? sourceHash[..8] : "unknown";
            var extension = kind == "configPre" ? "yaml" : "json";
            var name = $"{kind}-{stamp}-{suffix}.{extension}";
            WriteArchiveFile(Path.Combine(dir, name), sanitized);
            WriteArchiveFile(Path.Combine(dir, $"latest-{kind}.{extension}"), sanitized);
            var files = Directory.GetFiles(dir, $"{kind}-*.{extension}")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.CreationTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .Skip(10);
            foreach (var file in files) file.Delete();
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"v2Flux archive failed: {ex.GetType().Name}");
        }
    }

    private static void SanitizeLegacyArchive(string dir, string kind, string extension)
    {
        var latest = Path.Combine(dir, $"latest-{kind}.{extension}");
        var files = Directory.GetFiles(dir, $"{kind}-*.{extension}");
        foreach (var file in File.Exists(latest) ? files.Append(latest) : files)
        {
            TrySetArchiveMode(file, ArchiveFileMode);
            WriteArchiveFile(file, SanitizeArchiveContent(kind, File.ReadAllText(file)));
        }
    }

    private static void WriteArchiveFile(string path, string content)
    {
        File.WriteAllText(path, content);
        TrySetArchiveMode(path, ArchiveFileMode);
    }

    private static void TrySetArchiveMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"v2Flux archive permissions failed: {ex.GetType().Name}");
        }
    }

    private static readonly Regex ArchiveYamlSecretLine = new(
        """^(?<prefix>[ \t]*(?:-[ \t]+)*(?<quote>["']?)(?:password|secret|private-key|public-key|uuid|auth)\k<quote>[ \t]*:)(?=[ \t]|\r?$)""" +
        """(?<spacing>[ \t]*)(?<value>"(?:\\[^\r\n]|[^"\\\r\n])*"|'(?:''|[^'\r\n])*'|[^\r\n]*?)""" +
        """(?<suffix>[ \t]*(?:[ \t]#[^\r\n]*)?)(?=\r?$)""",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string SanitizeArchiveContent(string kind, string content)
    {
        if (kind == "configPre")
        {
            // Mihomo generation emits single-line scalar values. Keep their quoting style
            // (or add quotes for a plain scalar so the mask isn't read as an alias).
            return ArchiveYamlSecretLine.Replace(content, match => match.Groups["prefix"].Value +
                (match.Groups["spacing"].Length == 0 ? " " : match.Groups["spacing"].Value) +
                (match.Groups["value"].Value.StartsWith('"') ? "\"***\"" : "'***'") + match.Groups["suffix"].Value);
        }

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(content);
            if (json.RootElement.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array)
            {
                using var buffer = new MemoryStream();
                using var writer = new System.Text.Json.Utf8JsonWriter(buffer);
                WriteArchiveJson(writer, json.RootElement);
                writer.Flush();
                return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            // Invalid syntax or Unicode cannot be safely walked. Never archive the raw text.
        }
        return "{\"archive\":\"***\"}";
    }

    private static void WriteArchiveJson(System.Text.Json.Utf8JsonWriter writer, System.Text.Json.JsonElement element,
        bool keyContext = false, bool idContext = false, bool mask = false, bool headersContext = false)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name.ToLowerInvariant();
                    var secret = name is "password" or "secret" or "privatekey" or "private-key" or "publickey" or "public-key"
                        or "auth" or "psk" or "secretkey" or "presharedkey"
                        || (keyContext && name is "key" or "pass")
                        || (idContext && name == "id");
                    // Bridge user/username identifiers are intentionally kept in the
                    // archive, but never when they are values inside a headers map.
                    var username = !headersContext && (name is "username" or "user") && property.Value.ValueKind == System.Text.Json.JsonValueKind.String;
                    writer.WritePropertyName(property.Name);
                    // Header maps (Authorization/Cookie/etc.) can carry credentials
                    // under arbitrary keys, including "user"/"username"; mask every
                    // value inside `headers`.
                    var headerContext = name == "headers";
                    WriteArchiveJson(writer, property.Value,
                        keyContext || name is "settings" or "users" or "ss" or "wireguard" or "certificates",
                        idContext || name is "settings" or "users" or "vnext" or "clients",
                        secret || headerContext || headersContext || (mask && !username),
                        headersContext || headerContext);
                }
                writer.WriteEndObject();
                break;
            case System.Text.Json.JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteArchiveJson(writer, item, keyContext, idContext, mask, headersContext);
                writer.WriteEndArray();
                break;
            default:
                if (mask && element.ValueKind != System.Text.Json.JsonValueKind.Null) writer.WriteStringValue("***");
                else element.WriteTo(writer);
                break;
        }
    }

    private static int GetControllerPort(Config config)
    {
        // In the application, StatePort2 was initialized before loading any cores.
        // Headless callers can use the configured port without probing or binding it.
        if (Config.Inbound is not null && Config.TunModeItem is not null)
            return AppManager.Instance.StatePort2;

        var localPort = config.Inbound?.FirstOrDefault(x => x.Protocol == nameof(EInboundProtocol.socks))?.LocalPort ?? 10808;
        return localPort + (int)EInboundProtocol.api2 + (config.TunModeItem?.EnableTun == true ? 1 : 0);
    }

    private static int GetDistinctFreePort(int firstPort)
    {
        for (var candidate = DefaultProtectPort + 1; candidate <= ushort.MaxValue; candidate++)
        {
            var port = Utils.GetFreePort(candidate);
            if (port != firstPort)
            {
                return port;
            }
        }
        throw new InvalidOperationException("Unable to allocate distinct v2Flux ports.");
    }

    private static string ResolveSourcePath(string address)
        => File.Exists(address) ? address : Utils.GetConfigPath(address);

    private static JsonNode? PropertyIgnoreCase(JsonObject? obj, string name)
    {
        if (obj is null) return null;
        if (obj.TryGetPropertyValue(name, out var exact)) return exact;
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        }
        return null;
    }

    private static bool HasRoutingScript(JsonObject? routing)
    {
        var script = PropertyIgnoreCase(routing, "script");
        if (script is null)
            return false;
        return script switch
        {
            JsonValue value when value.TryGetValue<string>(out var code) => !string.IsNullOrWhiteSpace(code),
            JsonObject obj => obj.Count > 0,
            JsonArray array => array.Count > 0,
            _ => true,
        };
    }

    // Returns null when the source inbound list is present but malformed: the
    // converter then treats non-bridge inboundTag rules as fail-safe (unknown
    // topology) instead of assuming they are dead.
    private static IReadOnlyCollection<string>? CollectSourceInboundTags(JsonObject source)
    {
        var inboundsNode = PropertyIgnoreCase(source, "inbounds");
        if (inboundsNode is null) return [];
        if (inboundsNode is not JsonArray inbounds) return null;
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inbound in inbounds.OfType<JsonObject>())
        {
            var tagNode = PropertyIgnoreCase(inbound, "tag");
            if (tagNode is null) continue;
            var tag = JsonSupport.StrictString(tagNode);
            if (string.IsNullOrWhiteSpace(tag) || tag.Any(char.IsControl)) return null;
            tags.Add(tag);
        }
        return tags;
    }

    private static List<string> CollectServerDomainsOrIps(JsonObject source)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (source["outbounds"] is not JsonArray outbounds || outbounds.FirstOrDefault() is not JsonObject main)
        {
            return [];
        }

        AddString(main["settings"]?["address"], result);
        foreach (var key in new[] { "servers", "vnext" })
        {
            if (main["settings"]?[key] is JsonArray servers)
                foreach (var server in servers.OfType<JsonObject>()) AddString(server["address"], result);
        }
        if (main["settings"]?["peers"] is JsonArray peers)
        {
            foreach (var peer in peers.OfType<JsonObject>())
                if (peer["endpoint"] is JsonValue endpoint && endpoint.TryGetValue<string>(out var text) &&
                    Uri.TryCreate("udp://" + text, UriKind.Absolute, out var uri) && uri.Port > 0)
                    result.Add(uri.IdnHost);
        }
        return result.ToList();
    }

    private static void AddString(JsonNode? node, HashSet<string> result)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            result.Add(text.Trim());
        }
    }

    private static string NewControllerSecret()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static readonly Regex PreviewSecretLine = new(
        @"(?m)^([ \t]*(?:-[ \t]+)?(?:password|secret|private-key|public-key|username|uuid|auth|psk|short-id)[ \t]*:[ \t]*).*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string ComputeSemanticHash(PlanState state, MihomoMode mode, TunSettings tun,
        string xrayProcessPath, IReadOnlyList<UserRule> userRules, IReadOnlyList<UserRule> globalRules)
    {
        static string RuleSignature(IReadOnlyList<UserRule> rules)
            => string.Join("\u001e", rules.Where(rule => rule.Enabled).Select(rule =>
                $"{rule.Type}\u001f{rule.Value}\u001f{rule.Policy}\u001f{(rule.Flags is null ? string.Empty : string.Join(',', rule.Flags))}"));
        var builder = new StringBuilder();
        builder.Append("mode=").Append(mode).Append('\n');
        builder.Append("source=").Append(state.Plan.SourceHash).Append('\n');
        builder.Append("tun=").Append(TunFingerprint(tun)).Append('\n');
        builder.Append("xray=").Append(xrayProcessPath).Append('\n');
        builder.Append("servers=").Append(string.Join('\u001e', state.ServerDomainsOrIps)).Append('\n');
        builder.Append("rules=").Append(string.Join('\u001e', state.Converted.Lines)).Append('\n');
        builder.Append("catch=").Append(state.Converted.CatchAllPolicy).Append('\n');
        builder.Append("incomplete=").Append(state.Converted.Report.Incomplete).Append('\n');
        builder.Append("user=").Append(RuleSignature(userRules)).Append('\n');
        builder.Append("global=").Append(RuleSignature(globalRules)).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string MaskSecrets(string text)
        => PreviewSecretLine.Replace(text, "$1'***'");

    private static RetResult Failure(string message) => new(false, message, null);

    private static void LogFailure(string operation, Exception ex)
        => Logging.SaveLog($"V2FluxHostImpl.{operation}: {ex.GetType().Name}");
}
