using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
using ServiceLib.V2FlashL;
using V2FlashL.Core;
using V2FlashL.Diagnostics;
using V2FlashL.KillSwitch;

[assembly: InternalsVisibleTo("V2FlashL.Tests")]

namespace V2FlashL.Integration;

public sealed class V2FlashLHostImpl : IV2FlashLHost
{
    private const int DefaultBridgePort = 2080;
    private const int DefaultProtectPort = 2081;
    private const string PreIdPrefix = "v2fl-pre-";
    private const string TunDeviceName = "v2flashl_tun";
    private static readonly GuardState SharedGuard = new(EgressGuardFactory.Create());
    private readonly PlanStore _planStore;
    private readonly GuardState _guard;
    private readonly Action _beginShutdown;
    private readonly Func<Task> _saveConfig;

    public V2FlashLHostImpl(PlanStore? planStore = null)
        : this(planStore ?? PlanStore.Instance, SharedGuard,
            static () => CoreManager.Instance.BeginShutdown(), ConfigTextHandler.SaveConfig)
    {
    }

    internal V2FlashLHostImpl(PlanStore planStore, IEgressGuard guard, Action beginShutdown, Func<Task> saveConfig)
        : this(planStore, new GuardState(guard), beginShutdown, saveConfig)
    {
    }

    private V2FlashLHostImpl(PlanStore planStore, GuardState guard, Action beginShutdown, Func<Task> saveConfig)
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

    private static Config Config => ConfigTextHandler.Config;
    private static V2FlashLItem Settings => Config.V2FlashLItem ??= new();

    public bool IsEnabled => true;
    public bool KillSwitchEnabled
    {
        get { lock (_guard.StateLock) return Settings.KillSwitchEnabled; }
    }
    public bool IsTunOnlyMode => Settings.TunOnly;
    public bool CanStartTun => Environment.IsPrivilegedProcess || AppManager.Instance.LinuxSudoPwd.IsNotEmpty();
    public string DisplayVersion => V2FlashLConstants.DisplayVersion;
    public string UpdateVersion => Utils.GetVersionInfoFull();
    public string? ClashControllerSecret
        => _planStore.TryGetRunning(out var state) ? state.ControllerSecret : null;
    public int? ClashControllerPort
        => _planStore.TryGetRunning(out var state) ? state.ControllerPort : null;
    public bool IsHardKillSwitchArmed => EgressGuard.IsArmed;
    public string? EgressGuardStatus => _guard.Status;

    public bool IsV2FlashL(ProfileItem node)
        => node.PreSocksPort == V2FlashLConstants.PreSocksSentinel;

    public Task<SubscriptionMode?> AskSubscriptionModeAsync(IReadOnlyList<string> urls)
        => DialogHandler?.Invoke(urls) ?? Task.FromResult<SubscriptionMode?>(SubscriptionMode.V2RayN);

    public async Task OnCoreStartedAsync(CoreConfigContext? managedPreContext)
    {
        if (managedPreContext is null) return;
        var preNode = managedPreContext.Node;
        lock (_planStore.SyncRoot)
        {
            if (!_planStore.TryPromote(preNode.IndexId, preNode.Port, out var state))
                throw new InvalidOperationException("The started Mihomo pre-core does not match the prepared plan.");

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
        // The reason is intentionally not logged: it may be derived from a
        // subscription payload. Callers already surface a sanitized message.
        ClearRunningController();
        // A failed/unstable start must not lock the machine offline.
        if (!string.Equals(reason, "unexpected-core-exit", StringComparison.Ordinal))
        {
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
                var result = await DisarmEgressGuardUnderGateAsync(onlyIfArmed: true);
                if (result.Success)
                {
                    NoticeManager.Instance.SendMessageEx("Hard Kill Switch выключен в настройках.");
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

    public async Task RecoverEgressGuardAsync()
    {
        await GuardGate.WaitAsync();
        try
        {
            var result = await EgressGuard.RecoverStaleAsync();
            _guard.Status = result.Ok ? null : $"guard recovery: {result.Message}";
        }
        catch (Exception ex)
        {
            _guard.Status = $"guard recovery: {ex.GetType().Name}";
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
        Logging.SaveLog($"V2FlashL hard kill switch: {_guard.Status}");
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
                    NoticeManager.Instance.SendMessageEx("Kill Switch снят. После закрытия v2FlashL трафик пойдёт через сеть пользователя.");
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
        Logging.SaveLog($"V2FlashL hard kill switch: {_guard.Status}");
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
        if (!IsV2FlashL(node))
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
        var state = new PlanState { Plan = plan, ControllerSecret = NewControllerSecret() };
        var preId = PreIdPrefix + Guid.NewGuid().ToString("N");
        _planStore.Set(node.IndexId, preId, state);

        return new ProfileItem
        {
            IndexId = preId,
            CoreType = ECoreType.mihomo,
            ConfigType = EConfigType.SOCKS,
            Address = Global.Loopback,
            Port = bridgePort,
            Remarks = "v2FlashL TUN"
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
            if (!IsV2FlashL(node))
            {
                return Failure("Profile is not managed by v2FlashL.");
            }
            if (!_planStore.TryGet(node.IndexId, out var state))
            {
                return Failure("v2FlashL runtime plan was not initialized.");
            }

            state.IsAdapted = false;
            var sourcePath = ResolveSourcePath(node.Address);
            if (!File.Exists(sourcePath))
            {
                return Failure("v2FlashL source configuration was not found.");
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
            var routingRules = item.Source["routing"]?["rules"] as JsonArray ?? new JsonArray();
            state.Plan = adapted.Plan;
            state.Converted = XrayRuleConverter.Convert(routingRules, state.Plan.MainTag,
                MihomoConfigGenerator.ProxyName, adapted.OutboundProtocols, item.UserRulesMarker);
            var warningCount = adapted.Warnings.Count + item.Warnings.Count;
            if (warningCount > 0) Logging.SaveLog($"V2FlashL adaptation warnings: {warningCount}");
            if (state.Converted.Report.Incomplete)
            {
                Logging.SaveLog($"V2FlashL routing conversion incomplete: skipped={state.Converted.Report.Skipped.Count}");
            }
            state.ServerDomainsOrIps = CollectServerDomainsOrIps(item.Source);
            state.IsAdapted = true;
            var json = adapted.Config.ToJsonString();
            ArchiveConfig("config", json, state.Plan.SourceHash);

            return new RetResult(true, "v2FlashL Xray configuration generated.", json);
        }
        catch (Exception ex)
        {
            LogFailure(nameof(GenerateAdaptedXrayConfig), ex);
            return Failure("Failed to generate v2FlashL Xray configuration.");
        }
    }

    public RetResult GenerateMihomoConfig(CoreConfigContext preContext, string fileName)
    {
        lock (_planStore.SyncRoot) return GeneratePre(preContext);
    }

    public string? BuildPreviewMihomoConfig(string? userRulesText)
        => BuildPreviewMihomoConfig(userRulesText, globalRulesText: null);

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

                var app = Config;
                var item = app.TunModeItem ?? new TunModeItem();
                var dnsMode = item.DnsMode?.ToLowerInvariant() switch
                {
                    "redir-host" or "redir_host" => "redir-host",
                    _ => "fake-ip"
                };
                var tun = new TunSettings(
                    string.IsNullOrWhiteSpace(item.Stack) ? "mixed" : item.Stack,
                    item.StrictRoute,
                    item.Mtu > 0 ? item.Mtu : 9000,
                    dnsMode,
                    item.RouteExcludeAddress,
                    AutoRoute: item.AutoRoute, IPv6: item.EnableIPv6Address);
                var xrayExecutable = Utils.GetExeName("xray");
                var xrayProcessPath = Utils.GetBinPath(xrayExecutable, ECoreType.Xray.ToString());
                if (!File.Exists(xrayProcessPath))
                {
                    xrayProcessPath = xrayExecutable;
                }
                // A Global editor preview shows the Global mode even if Rule is currently active.
                var mode = globalRulesText is not null || string.Equals(app.V2FlashLItem?.RoutingMode, "global", StringComparison.OrdinalIgnoreCase)
                    ? MihomoMode.Global
                    : MihomoMode.Rule;
                var rules = UserRuleTextParser.Parse(userRulesText ?? app.V2FlashLItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
                var globalRules = UserRuleTextParser.Parse(globalRulesText ?? app.V2FlashLItem?.GlobalRulesText, MihomoConfigGenerator.ProxyName);
                var yaml = MihomoConfigGenerator.Generate(new MihomoGenerationInput(
                    state.Plan,
                    state.Converted,
                    rules,
                    mode,
                    tun,
                    state.ServerDomainsOrIps,
                    state.ControllerPort,
                    xrayProcessPath,
                    state.ControllerSecret,
                    GlobalUserRules: globalRules));
                var header = string.Join('\n',
                    "# v2FlashL preview config",
                    $"# mode: {mode}",
                    $"# user-rules: {rules.Count(x => x.Enabled)}",
                    string.Empty);
                return header + MaskSecrets(yaml);
            }
            catch (Exception ex)
            {
                LogFailure(nameof(BuildPreviewMihomoConfig), ex);
                return null;
            }
        }
    }



    private RetResult GeneratePre(CoreConfigContext preContext)
    {
        try
        {
            var node = preContext.Node;
            var found = string.IsNullOrEmpty(node.IndexId) ? _planStore.TryGet(node.Port, out var state) : _planStore.TryGet(node.IndexId, out state);
            if (!found || !state.IsAdapted || node.Port != state.Plan.BridgePort)
            {
                return Failure("v2FlashL runtime plan was not found for the Mihomo pre-core.");
            }

            var item = preContext.AppConfig.TunModeItem ?? new TunModeItem();
            // v2RayN UI exposes Default/disabled/native/hijack; Mihomo only
            // understands fake-ip/redir-host. Default to fake-ip for all modes
            // that do not explicitly request redir-host.
            var dnsMode = item.DnsMode?.ToLowerInvariant() switch
            {
                "redir-host" or "redir_host" => "redir-host",
                _ => "fake-ip"
            };
            var tun = new TunSettings(
                string.IsNullOrWhiteSpace(item.Stack) ? "mixed" : item.Stack,
                item.StrictRoute,
                item.Mtu > 0 ? item.Mtu : 9000,
                dnsMode,
                item.RouteExcludeAddress,
                AutoRoute: item.AutoRoute, IPv6: item.EnableIPv6Address);
            var xrayExecutable = Utils.GetExeName("xray");
            var xrayProcessPath = Utils.GetBinPath(xrayExecutable, ECoreType.Xray.ToString());
            if (!File.Exists(xrayProcessPath))
            {
                xrayProcessPath = xrayExecutable;
            }
            var mode = ResolveMode(preContext);
            var userRules = UserRuleTextParser.Parse(preContext.AppConfig.V2FlashLItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
            var globalRules = UserRuleTextParser.Parse(preContext.AppConfig.V2FlashLItem?.GlobalRulesText, MihomoConfigGenerator.ProxyName);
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
            var header = string.Join('\n',
                "# v2FlashL generated config",
                $"# mode: {mode}",
                $"# routing: {preContext.RoutingItem?.Remarks ?? "unknown"}",
                $"# converted-rules: {state.Converted.Report.Converted.Count}",
                $"# skipped-rules: {state.Converted.Report.Skipped.Count}",
                $"# user-rules: {userRules.Count(x => x.Enabled)}",
                string.Empty);
            yaml = header + yaml;
            ArchiveConfig("configPre", yaml, state.Plan.SourceHash);
            state.ControllerPort = controllerPort;
            _planStore.MarkPrepared(state);
            return new RetResult(true, "v2FlashL Mihomo configuration generated.", yaml);
        }
        catch (Exception ex)
        {
            LogFailure(nameof(GenerateMihomoConfig), ex);
            return Failure("Failed to generate v2FlashL Mihomo configuration.");
        }
    }

    private static MihomoMode ResolveMode(CoreConfigContext preContext)
    {
        // The v2FlashL routing selector (Global/Rules) is authoritative. The
        // v2RayN routing item is only a fallback for old configs.
        var configured = preContext.AppConfig.V2FlashLItem?.RoutingMode?.ToLowerInvariant();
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
    private const string ArchiveReadme = "v2FlashL generated configs (last 10 per kind).\r\nsecrets masked; raw runtime configs are not stored\r\n";
    private static int _archiveWindowsModeLogged;

    private static void ArchiveConfig(string kind, string content, string sourceHash)
    {
        try
        {
            var dir = Path.Combine(Utils.GetBinConfigPath(), "v2flashl-archive");
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref _archiveWindowsModeLogged, 1) == 0)
                Logging.SaveLog("V2FlashL archive: using inherited Windows ACLs.");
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
            Logging.SaveLog($"V2FlashL archive failed: {ex.GetType().Name}");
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
            Logging.SaveLog($"V2FlashL archive permissions failed: {ex.GetType().Name}");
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
        bool keyContext = false, bool idContext = false, bool mask = false)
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
                    var username = (name is "username" or "user") && property.Value.ValueKind == System.Text.Json.JsonValueKind.String;
                    writer.WritePropertyName(property.Name);
                    WriteArchiveJson(writer, property.Value,
                        keyContext || name is "settings" or "users" or "ss" or "wireguard",
                        idContext || name is "settings" or "users" or "vnext" or "clients",
                        secret || (mask && !username));
                }
                writer.WriteEndObject();
                break;
            case System.Text.Json.JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteArchiveJson(writer, item, keyContext, idContext, mask);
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
        throw new InvalidOperationException("Unable to allocate distinct v2FlashL ports.");
    }

    private static string ResolveSourcePath(string address)
        => File.Exists(address) ? address : Utils.GetConfigPath(address);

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
        @"(?m)^(\s*(?:password|secret|private-key|public-key|username)\s*:\s*).*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string MaskSecrets(string text)
        => PreviewSecretLine.Replace(text, "$1'***'");

    private static RetResult Failure(string message) => new(false, message, null);

    private static void LogFailure(string operation, Exception ex)
        => Logging.SaveLog($"V2FlashLHostImpl.{operation}: {ex.GetType().Name}");
}
