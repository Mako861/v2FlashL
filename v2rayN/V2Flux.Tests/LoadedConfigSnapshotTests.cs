using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ServiceLib.Enums;
using ServiceLib.Handler.Data;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Entities;
using ServiceLib.V2Flux;
using V2Flux.Integration;

namespace V2Flux.Tests;

/// <summary>
/// "Loaded config" buttons must show the configuration actually handed to the
/// running cores (including converted subscription rules and the latest
/// hot-reload), with credentials masked and nothing shown when VPN is off.
/// </summary>
[NotInParallel]
public class LoadedConfigSnapshotTests
{
    private const string SourcePayload = """
    {"remarks":"test","inbounds":[{"protocol":"tun","tag":"tun"}],
     "outbounds":[
       {"tag":"proxy","protocol":"vless","settings":{"address":"server.example","servers":[{"address":"203.0.113.7"}]},"streamSettings":{"network":"ws","wsSettings":{"headers":{"Authorization":["Bearer header-secret"],"Cookie":["session=header-cookie"]}},"tlsSettings":{"certificates":[{"certificate":["public-cert"],"key":["pem-key-secret"]}]}}},
       {"tag":"direct","protocol":"freedom"}
     ],
     "routing":{"domainStrategy":"IPIfNonMatch","rules":[
       {"type":"field","ruleTag":"DNS-DOH","inboundTag":["dnsapp"],"outboundTag":"proxy"},
       {"type":"field","ruleTag":"torrent-port","port":"6881-6999","outboundTag":"direct"},
       {"type":"field","ruleTag":"torrent-process","process":["regexp:(?i)^qbittorrent(?:\\.exe)?$"],"outboundTag":"direct"},
       {"type":"field","ruleTag":"final","network":"tcp,udp","outboundTag":"direct"}
     ]}}
""";

    [Test]
    public async Task LoadedSnapshotsShowConvertedRulesAndMaskSecrets()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-loaded-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            ConfigState.Instance.SetCurrent(new Config { V2FluxItem = new V2FluxItem { TunOnly = false } });
            var config = TestConfig();
            var node = new ProfileItem
            {
                IndexId = "main-loaded",
                PreSocksPort = V2FluxConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };
            var pre = host.CreateTunPreCore(node, config)!;
            await Assert.That(store.TryGet(pre.IndexId, out var state)).IsTrue();
            await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
            var context = new CoreConfigContext { Node = pre, RunCoreType = ECoreType.mihomo, AppConfig = config };
            await Assert.That(host.GenerateMihomoConfig(context, string.Empty).Success).IsTrue();

            // Nothing is loaded before the managed pair is promoted.
            await Assert.That(host.GetLoadedMihomoConfig()).IsNull();
            await Assert.That(host.GetLoadedXrayConfig()).IsNull();

            await host.OnCoreStartedAsync(context);

            var mihomo = host.GetLoadedMihomoConfig();
            await Assert.That(mihomo).IsNotNull();
            await Assert.That(mihomo!.Core).IsEqualTo("Mihomo");
            await Assert.That(mihomo.Content).Contains("DST-PORT,6881-6999,DIRECT");
            await Assert.That(mihomo.Content).Contains("PROCESS-NAME-REGEX,(?-i)(?i)^qbittorrent");
            await Assert.That(mihomo.Content).Contains("incomplete: false");
            await Assert.That(mihomo.Content.TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
            await Assert.That(mihomo.Content).DoesNotContain(state.Plan.BridgeUser);
            await Assert.That(mihomo.Content).DoesNotContain(state.Plan.BridgePass);
            await Assert.That(mihomo.Content).DoesNotContain(state.Plan.ProtectKeyBase64);
            await Assert.That(mihomo.Content).DoesNotContain(state.ControllerSecret!);
            await Assert.That(mihomo.Content).Contains("'***'");
            await Assert.That(mihomo.Notes!.Any(note => note.Contains("Правила из Xray routing"))).IsTrue();
            await Assert.That(mihomo.Notes!.Any(note => note.Contains("informational skip only"))).IsTrue();
            await Assert.That(mihomo.CapturedAtUtc).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1));

            var xray = host.GetLoadedXrayConfig();
            await Assert.That(xray).IsNotNull();
            await Assert.That(xray!.Core).IsEqualTo("Xray");
            await Assert.That(JsonNode.Parse(xray.Content)).IsNotNull();
            await Assert.That(xray.Content).Contains("v2fl-bridge");
            await Assert.That(xray.Content).Contains("dialerProxy");
            await Assert.That(xray.Content).DoesNotContain("header-secret");
            await Assert.That(xray.Content).DoesNotContain("header-cookie");
            await Assert.That(xray.Content).DoesNotContain("pem-key-secret");
            await Assert.That(xray.Content).Contains("public-cert");
            await Assert.That(xray.Content).DoesNotContain(state.Plan.BridgeUser);
            await Assert.That(xray.Content).DoesNotContain(state.Plan.BridgePass);
            await Assert.That(xray.Content).DoesNotContain(state.Plan.ProtectKeyBase64);
            await Assert.That(xray.Content).Contains("***");
            await Assert.That(xray.Notes!.Any(note => note.Contains("routing сведён"))).IsTrue();

            await host.OnCoreStoppedAsync();
            await Assert.That(host.GetLoadedMihomoConfig()).IsNull();
            await Assert.That(host.GetLoadedXrayConfig()).IsNull();
            await Assert.That(host.GetRunningMihomoYaml()).IsNull();
        }
        finally
        {
            await host.OnCoreStoppedAsync();
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task HotReloadReplacesLoadedMihomoSnapshot()
    {
        var oldConfig = ConfigState.Instance.Current;
        var oldHost = V2FluxHost.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-reload-snapshot-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        HttpListener? listener = null;
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            var controllerPort = FreePort();
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{controllerPort}/");
            listener.Start();
            var put = Task.Run(async () =>
            {
                var http = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(http.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                http.Response.StatusCode = 204;
                http.Response.Close();
                return body;
            });
            var v2fl = new V2FluxItem { TunOnly = false, UserRulesText = "DOMAIN,before-reload.test,DIRECT" };
            ConfigState.Instance.SetCurrent(new Config { V2FluxItem = v2fl });
            V2FluxHost.Current = host;
            var config = TestConfig();
            config.V2FluxItem = v2fl;
            config.Inbound = [new InItem { Protocol = nameof(EInboundProtocol.socks), LocalPort = controllerPort - (int)EInboundProtocol.api2 }];
            var node = new ProfileItem
            {
                IndexId = "main-hot-reload",
                Remarks = "test profile",
                PreSocksPort = V2FluxConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };
            var pre = host.CreateTunPreCore(node, config)!;
            await Assert.That(store.TryGet(pre.IndexId, out var state)).IsTrue();
            await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
            var context = new CoreConfigContext { Node = pre, RunCoreType = ECoreType.mihomo, AppConfig = config };
            await Assert.That(host.GenerateMihomoConfig(context, string.Empty).Success).IsTrue();
            await host.OnCoreStartedAsync(context);

            var before = host.GetLoadedMihomoConfig()!;
            await Assert.That(before.Content).Contains("DOMAIN,before-reload.test,DIRECT");
            await Assert.That(before.Content).DoesNotContain("DOMAIN,after-reload.test,DIRECT");
            await Assert.That(before.Notes![0]).Contains("запущен");
            var xrayBefore = host.GetLoadedXrayConfig();

            var current = ConfigState.Instance.Current;
            current.V2FluxItem!.UserRulesText = "DOMAIN,after-reload.test,DIRECT";
            var reload = await host.TryHotReloadConfigAsync();
            await Assert.That(reload.Success).IsTrue().Because(reload.Msg ?? "no error");
            var sent = JsonNode.Parse(await put.WaitAsync(TimeSpan.FromSeconds(10)))!["payload"]!.GetValue<string>();
            await Assert.That(sent).Contains("DOMAIN,after-reload.test,DIRECT");
            await Assert.That(sent).DoesNotContain("DOMAIN,before-reload.test,DIRECT");

            var after = host.GetLoadedMihomoConfig()!;
            await Assert.That(after.Content).Contains("DOMAIN,after-reload.test,DIRECT");
            await Assert.That(after.Content).DoesNotContain("DOMAIN,before-reload.test,DIRECT");
            await Assert.That(after.Notes![0]).Contains("hot-reload");
            await Assert.That(after.CapturedAtUtc).IsGreaterThanOrEqualTo(before.CapturedAtUtc);
            // Xray was not restarted by a rules hot-reload, so neither its snapshot
            // nor its load timestamp may change when only Mihomo is reloaded.
            var xrayAfter = host.GetLoadedXrayConfig()!;
            await Assert.That(xrayAfter.Content).IsEqualTo(xrayBefore!.Content);
            await Assert.That(xrayAfter.CapturedAtUtc).IsEqualTo(xrayBefore.CapturedAtUtc);
            await Assert.That(after.HotReloaded).IsTrue();
            await Assert.That(xrayAfter.HotReloaded).IsFalse();
            // Metadata for the "loaded now" header: profile, plan hash and real runtime file.
            await Assert.That(after.ProfileName).IsEqualTo("test profile");
            await Assert.That(after.PlanHash).IsNotNull();
            await Assert.That(after.FilePath!).EndsWith("configPre.json");
            await Assert.That(xrayAfter.FilePath!).EndsWith("config.json");
            // Rollback uses the raw in-memory YAML (secrets included); it must track
            // the last applied Mihomo config and clear when the pair stops.
            await Assert.That(host.GetRunningMihomoYaml()).Contains("DOMAIN,after-reload.test,DIRECT");
            await Assert.That(host.GetRunningMihomoYaml()).Contains(state.ControllerSecret!);
            // A failed hot-switch rollback reloads the old pair: metadata must no
            // longer claim the config came from a hot-reload.
            var beforeRollback = host.GetLoadedMihomoConfig()!;
            host.OnHotSwitchRolledBack();
            var afterRollback = host.GetLoadedMihomoConfig()!;
            await Assert.That(afterRollback.HotReloaded).IsFalse();
            await Assert.That(afterRollback.CapturedAtUtc).IsGreaterThanOrEqualTo(beforeRollback.CapturedAtUtc);
            await Assert.That(afterRollback.Notes![0]).DoesNotContain("hot-reload");
        }
        finally
        {
            await host.OnCoreStoppedAsync();
            V2FluxHost.Current = oldHost;
            ConfigState.Instance.SetCurrent(oldConfig);
            try { listener?.Stop(); listener?.Close(); } catch { }
            File.Delete(source);
        }
    }

    [Test]
    public async Task AliasedXrayKeysKeepInboundAndDomainStrategySemantics()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-alias-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            // Xray's JSON decoder accepts case-insensitive aliases. Inbounds/Tag
            // must be recognised so inboundTag=["tun"] stays fail-safe; Routing/
            // Rules/DomainStrategy must be read so IPIfNonMatch is not lost.
            await File.WriteAllTextAsync(source, """
            {"remarks":"alias","Inbounds":[{"Tag":"tun","protocol":"tun"}],
             "outbounds":[{"tag":"proxy","protocol":"vless","settings":{}},{"tag":"direct","protocol":"freedom"}],
             "Routing":{"DomainStrategy":"IPIfNonMatch","Rules":[
               {"type":"field","ip":["203.0.113.0/24"],"outboundTag":"direct"},
               {"type":"field","inboundTag":["tun"],"outboundTag":"block"},
               {"type":"field","network":"tcp,udp","outboundTag":"direct"}
             ]}}
            """);
            ConfigState.Instance.SetCurrent(new Config { V2FluxItem = new V2FluxItem { TunOnly = false } });
            var node = new ProfileItem
            {
                IndexId = "alias-plan",
                PreSocksPort = V2FluxConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };
            _ = host.CreateTunPreCore(node, TestConfig());
            await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
            await Assert.That(store.TryGet(node.IndexId, out var state)).IsTrue();

            await Assert.That(state.Converted.Report.Incomplete).IsTrue();
            await Assert.That(state.Converted.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve");
            await Assert.That(state.Converted.CatchAllPolicy).IsNull();
            await Assert.That(state.Converted.Report.Skipped.Any(reason => reason.Contains("original inbound", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task AliasedDomainStrategyAndRulesEnableIpIfNonMatchSecondPass()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-alias-ds-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, """
            {"remarks":"alias-ds","Inbounds":[{"Tag":"tun","protocol":"tun"}],
             "outbounds":[{"tag":"proxy","protocol":"vless","settings":{}},{"tag":"direct","protocol":"freedom"}],
             "Routing":{"DomainStrategy":"IPIfNonMatch","Rules":[
               {"type":"field","ip":["203.0.113.0/24"],"outboundTag":"direct"},
               {"type":"field","domain":["full:must-proxy.test"],"outboundTag":"proxy"}
             ]}}
            """);
            ConfigState.Instance.SetCurrent(new Config { V2FluxItem = new V2FluxItem { TunOnly = false } });
            var node = new ProfileItem
            {
                IndexId = "alias-ds-plan",
                PreSocksPort = V2FluxConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };
            _ = host.CreateTunPreCore(node, TestConfig());
            await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
            await Assert.That(store.TryGet(node.IndexId, out var state)).IsTrue();

            await Assert.That(state.Converted.Report.Incomplete).IsFalse();
            await Assert.That(state.Converted.CatchAllPolicy).IsNull();
            await Assert.That(state.Converted.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve");
            await Assert.That(state.Converted.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT");
            await Assert.That(state.Converted.Report.Warnings.Any(warning => warning.Contains("second pass", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task RedundantReloadIsDetectedOnlyForSemanticallyIdenticalConfig()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-redundant-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, """
            {"remarks":"redundant","inbounds":[{"protocol":"tun","tag":"tun"}],
             "outbounds":[{"tag":"proxy","protocol":"vless","settings":{}},{"tag":"direct","protocol":"freedom"}],
             "routing":{"rules":[
               {"type":"field","domain":["full:example.test"],"outboundTag":"proxy"},
               {"type":"field","network":"tcp,udp","outboundTag":"direct"}
             ]}}
            """);
            var config = TestConfig();
            config.V2FluxItem = new V2FluxItem { TunOnly = false, UserRulesText = "DOMAIN,user.test,DIRECT" };
            ConfigState.Instance.SetCurrent(config);

            async Task<ProfileItem> StartPlanAsync(string indexId)
            {
                var node = new ProfileItem
                {
                    IndexId = indexId,
                    PreSocksPort = V2FluxConstants.PreSocksSentinel,
                    ConfigType = EConfigType.Custom,
                    Address = source
                };
                var pre = host.CreateTunPreCore(node, config)!;
                await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
                var context = new CoreConfigContext { Node = pre, RunCoreType = ECoreType.mihomo, AppConfig = config };
                await Assert.That(host.GenerateMihomoConfig(context, string.Empty).Success).IsTrue();
                return pre;
            }

            var first = await StartPlanAsync("redundant-1");
            await host.OnCoreStartedAsync(new CoreConfigContext { Node = first, RunCoreType = ECoreType.mihomo, AppConfig = config });

            // Same profile, rules, mode, TUN and user rules: must be skipped as redundant.
            var second = await StartPlanAsync("redundant-2");
            await Assert.That(host.IsCandidateRedundant(second)).IsTrue();
            host.DiscardCandidate(second);
            await Assert.That(host.IsCandidateRedundant(second)).IsFalse();

            // A user-rule change is a real configuration change and must not be skipped.
            config.V2FluxItem.UserRulesText = "DOMAIN,changed.test,DIRECT";
            var changed = await StartPlanAsync("redundant-3");
            await Assert.That(host.IsCandidateRedundant(changed)).IsFalse();
        }
        finally
        {
            await host.OnCoreStoppedAsync();
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static Config TestConfig() => new()
    {
        TunModeItem = new TunModeItem
        {
            Stack = "mixed",
            StrictRoute = true,
            Mtu = 9000,
            DnsMode = "fake-ip",
            RouteExcludeAddress = []
        }
    };
}
