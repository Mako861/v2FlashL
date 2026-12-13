using System.Globalization;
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

namespace V2FlashL.Integration;

public sealed class V2FlashLHostImpl : IV2FlashLHost
{
    private const int DefaultBridgePort = 2080;
    private const int DefaultProtectPort = 2081;
    private const string PreIdPrefix = "v2fl-pre-";
    private const string TunDeviceName = "v2flashl_tun";
    private static readonly IEgressGuard EgressGuard = EgressGuardFactory.Create();
    private static readonly SemaphoreSlim GuardGate = new(1, 1);
    private readonly PlanStore _planStore;
    private bool _keepGuardOnStop;
    private string? _egressGuardStatus;

    public V2FlashLHostImpl(PlanStore? planStore = null)
    {
        _planStore = planStore ?? PlanStore.Instance;
    }

    public static Func<IReadOnlyList<string>, Task<SubscriptionMode?>>? DialogHandler { get; set; }

    private static Config Config => ConfigTextHandler.Config;
    private static V2FlashLItem Settings => Config.V2FlashLItem ??= new();

    public bool IsEnabled => true;
    public bool KillSwitchEnabled => Settings.KillSwitchEnabled;
    public bool IsTunOnlyMode => Settings.TunOnly;
    public bool CanStartTun => Environment.IsPrivilegedProcess || AppManager.Instance.LinuxSudoPwd.IsNotEmpty();
    public string DisplayVersion => V2FlashLConstants.DisplayVersion;
    public string UpdateVersion => Utils.GetVersionInfoFull();
    public string? ClashControllerSecret
        => _planStore.TryGetRunning(out var state) ? state.ControllerSecret : null;
    public int? ClashControllerPort
        => _planStore.TryGetRunning(out var state) ? state.ControllerPort : null;
    public bool IsHardKillSwitchArmed => EgressGuard.IsArmed;
    public string? EgressGuardStatus => _egressGuardStatus;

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
        if (EgressGuard.IsArmed)
        {
            await DisarmEgressGuardAsync();
        }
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
        if (!_keepGuardOnStop)
        {
            await DisarmEgressGuardAsync();
        }
    }

    public async Task OnCoreFailedAsync(string reason)
    {
        // The reason is intentionally not logged: it may be derived from a
        // subscription payload. Callers already surface a sanitized message.
        ClearRunningController();
        // Arm only for a real crash. A failed/unstable start (bad rules, no
        // privileges) must not lock the machine offline; clear any stale block.
        if (!string.Equals(reason, "unexpected-core-exit", StringComparison.Ordinal))
        {
            _keepGuardOnStop = false;
            await DisarmEgressGuardAsync();
            return;
        }
        // Keep the guard armed after a crash: traffic must go nowhere until the
        // user disarms it or the application exits.
        _keepGuardOnStop = true;
        if (Settings.KillSwitchHard && KillSwitchEnabled)
        {
            await ArmEgressGuardAsync();
            NoticeManager.Instance.SendMessageEx(EgressGuard.IsArmed
                ? "Hard Kill Switch: сеть заблокирована до снятия блокировки."
                : $"Hard Kill Switch не смог включиться: {_egressGuardStatus ?? "неизвестная ошибка"}. Сеть не заблокирована.");
        }
        else
        {
            NoticeManager.Instance.SendMessageEx("Hard Kill Switch выключен в настройках — блокировка сети не применялась.");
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

    public async Task<RetResult> DisarmHardKillSwitchAsync()
    {
        _keepGuardOnStop = false;
        return await DisarmEgressGuardAsync();
    }

    public async Task RecoverEgressGuardAsync()
    {
        try
        {
            var result = await EgressGuard.RecoverStaleAsync();
            _egressGuardStatus = result.Ok ? null : $"guard recovery: {result.Message}";
        }
        catch (Exception ex)
        {
            _egressGuardStatus = $"guard recovery: {ex.GetType().Name}";
        }
    }

    public async Task OnAppClosingAsync()
    {
        CoreManager.Instance.BeginShutdown();
        var wasArmed = EgressGuard.IsArmed;
        _keepGuardOnStop = false;
        await DisarmEgressGuardAsync();
        if (wasArmed)
        {
            NoticeManager.Instance.SendMessageEx("Kill Switch снят. После закрытия v2FlashL трафик пойдёт через сеть пользователя.");
        }
    }

    private async Task ArmEgressGuardAsync()
    {
        await GuardGate.WaitAsync();
        try
        {
            // Serialized arming: a second failure must not open a second WFP
            // session while the previous one is still blocking the network.
            if (EgressGuard.IsArmed)
            {
                return;
            }
            var result = await EgressGuard.ArmAsync(new EgressGuardOptions(
                TunDeviceName,
                ResolveMihomoPath() ?? string.Empty,
                AllowLan: true,
                AllowDhcp: true));
            _egressGuardStatus = result.Ok
                ? $"{EgressGuard.PlatformName}: armed"
                : $"guard error: {result.Message}";
            Logging.SaveLog($"V2FlashL hard kill switch: {_egressGuardStatus}");
        }
        catch (Exception ex)
        {
            _egressGuardStatus = $"guard error: {ex.GetType().Name}";
            Logging.SaveLog($"V2FlashL hard kill switch failed: {ex.GetType().Name}");
        }
        finally
        {
            GuardGate.Release();
        }
    }

    private async Task<RetResult> DisarmEgressGuardAsync()
    {
        await GuardGate.WaitAsync();
        try
        {
            var result = await EgressGuard.DisarmAsync();
            _egressGuardStatus = result.Ok ? null : $"guard disarm: {result.Message}";
            return new RetResult(result.Ok, _egressGuardStatus ?? "Kill Switch снят.", null);
        }
        catch (Exception ex)
        {
            _egressGuardStatus = $"guard disarm: {ex.GetType().Name}";
            return new RetResult(false, _egressGuardStatus, null);
        }
        finally
        {
            GuardGate.Release();
        }
    }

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
        Settings.KillSwitchEnabled = enabled;
        Settings.KillSwitchPausedUntil = null;
        await ConfigTextHandler.SaveConfig();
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
                var mode = string.Equals(app.V2FlashLItem?.RoutingMode, "global", StringComparison.OrdinalIgnoreCase)
                    ? MihomoMode.Global
                    : MihomoMode.Rule;
                var rules = UserRuleTextParser.Parse(userRulesText ?? app.V2FlashLItem?.UserRulesText, MihomoConfigGenerator.ProxyName);
                var yaml = MihomoConfigGenerator.Generate(new MihomoGenerationInput(
                    state.Plan,
                    state.Converted,
                    rules,
                    mode,
                    tun,
                    state.ServerDomainsOrIps,
                    state.ControllerPort,
                    xrayProcessPath,
                    state.ControllerSecret));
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
                state.ControllerSecret);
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

    private static void ArchiveConfig(string kind, string content, string sourceHash)
    {
        try
        {
            var dir = Path.Combine(Utils.GetBinConfigPath(), "v2flashl-archive");
            Directory.CreateDirectory(dir);
            var readme = Path.Combine(dir, "README.txt");
            if (!File.Exists(readme))
            {
                File.WriteAllText(readme, "v2FlashL generated configs (last 10 per kind).\r\nThese files contain runtime secrets (keys/passwords); do not share them.\r\n");
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var suffix = sourceHash.Length >= 8 ? sourceHash[..8] : "unknown";
            var extension = kind == "configPre" ? "yaml" : "json";
            var name = $"{kind}-{stamp}-{suffix}.{extension}";
            File.WriteAllText(Path.Combine(dir, name), content);
            File.WriteAllText(Path.Combine(dir, $"latest-{kind}.{extension}"), content);
            var files = Directory.GetFiles(dir, $"{kind}-*.{extension}")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(10)
                .Select(f => f.FullName)
                .ToList();
            foreach (var file in files) File.Delete(file);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"V2FlashL archive failed: {ex.GetType().Name}");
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
