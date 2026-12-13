using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ServiceLib.Enums;
using ServiceLib.Handler.Data;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Entities;
using ServiceLib.V2FlashL;
using V2FlashL.Integration;
using YamlDotNet.RepresentationModel;

namespace V2FlashL.Tests;

[NotInParallel]
public class HostTests
{
    [Test]
    public async Task CreateTunPreCoreCreatesPlanWithoutMutatingLiveTun()
    {
        var store = new PlanStore();
        var host = new V2FlashLHostImpl(store);
        var config = TestConfig();
        var node = new ProfileItem { IndexId = "main-1", PreSocksPort = V2FlashLConstants.PreSocksSentinel };

        var pre = host.CreateTunPreCore(node, config);

        await Assert.That(host.IsV2FlashL(node)).IsTrue();
        await Assert.That(pre).IsNotNull();
        await Assert.That(pre!.CoreType).IsEqualTo(ECoreType.mihomo);
        await Assert.That(pre.ConfigType).IsEqualTo(EConfigType.SOCKS);
        await Assert.That(config.TunModeItem.EnableTun).IsFalse(); // preflight owns the live setting
        await Assert.That(store.TryGet(node.IndexId, out var state)).IsTrue();
        await Assert.That(state.Plan.BridgePort).IsNotEqualTo(state.Plan.ProtectPort);

        var normal = new ProfileItem { IndexId = "normal", PreSocksPort = 0 };
        await Assert.That(host.CreateTunPreCore(normal, TestConfig())).IsNull();
    }

    [Test]
    public async Task GenerateAdaptedXrayAndMihomoConfigs()
    {
        var source = Path.Combine(Path.GetTempPath(), $"v2flashl-source-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(source, """
            {"remarks":"test","inbounds":[{"protocol":"tun"}],"outbounds":[{"tag":"proxy","protocol":"vless","settings":{"address":"server.example","servers":[{"address":"203.0.113.7"}]},"streamSettings":{"tlsSettings":{"serverName":"tls.example"}}}],"routing":{"rules":[{"type":"field","domain":["domain:example.org"],"outboundTag":"proxy"}]}}
            """);
            var store = new PlanStore();
            var host = new V2FlashLHostImpl(store);
            var config = TestConfig();
            var node = new ProfileItem
            {
                IndexId = "main-2",
                PreSocksPort = V2FlashLConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };
            var pre = host.CreateTunPreCore(node, config)!;

            var xray = host.GenerateAdaptedXrayConfig(node, string.Empty);
            await Assert.That(xray.Success).IsTrue();
            var json = JsonNode.Parse(xray.Data!.ToString()!)!.AsObject();
            await Assert.That(json["inbounds"]!.AsArray().Any(x => x?["protocol"]?.GetValue<string>() == "tun")).IsFalse();
            await Assert.That(json.ToJsonString()).Contains("v2fl-bridge");
            await Assert.That(json.ToJsonString()).Contains("v2fl-protect");
            await Assert.That(json.ToJsonString()).Contains("dialerProxy");

            var context = new CoreConfigContext
            {
                Node = pre,
                RunCoreType = ECoreType.mihomo,
                AppConfig = config
            };
            var mihomo = host.GenerateMihomoConfig(context, string.Empty);
            await Assert.That(mihomo.Success).IsTrue().Because(mihomo.Msg ?? "no error message");
            var yaml = mihomo.Data!.ToString()!;
            await Assert.That(yaml).Contains("tun:");
            await Assert.That(yaml).Contains("listeners:");
            await Assert.That(yaml).Contains("proxies:");
            await Assert.That(yaml).Contains("MATCH,→ Xray");
            await Assert.That(yaml).Contains("server.example");
            await Assert.That(yaml).Contains("PROCESS-NAME,xray,DIRECT");
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            await Assert.That(stream.Documents).Count().IsEqualTo(1);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Test]
    public async Task ReloadKeepsRunningCredentialsUntilTheCandidateStarts()
    {
        var source = Path.Combine(Path.GetTempPath(), $"v2flashl-reload-{Guid.NewGuid():N}.json");
        var oldConfig = ConfigState.Instance.Current;
        var store = new PlanStore();
        var host = new V2FlashLHostImpl(store);
        using var controller = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            await File.WriteAllTextAsync(source, """
            {"remarks":"test","outbounds":[{"tag":"proxy","protocol":"vless","settings":{}}],"routing":{"rules":[]}}
            """);
            // Use an already-bound loopback port to reproduce a running Mihomo.
            // The headless host resolves it from the candidate's config.
            controller.Start();
            var port = ((IPEndPoint)controller.LocalEndpoint).Port;
            var endpoint = $"external-controller: '127.0.0.1:{port}'";
            var config = TestConfig();
            config.Inbound = [new InItem { Protocol = nameof(EInboundProtocol.socks), LocalPort = port - (int)EInboundProtocol.api2 }];
            ConfigState.Instance.SetCurrent(new Config { V2FlashLItem = new V2FlashLItem { TunOnly = false } });
            var node = new ProfileItem
            {
                IndexId = "main-reload",
                PreSocksPort = V2FlashLConstants.PreSocksSentinel,
                ConfigType = EConfigType.Custom,
                Address = source
            };

            var (first, firstState, firstYaml) = await PrepareCandidate();
            var firstSecret = firstState.ControllerSecret!;
            await Assert.That(firstSecret.Length).IsGreaterThanOrEqualTo(32);
            foreach (var character in new[] { "=", "+", "/" }) await Assert.That(firstSecret).DoesNotContain(character);
            await Assert.That(firstYaml).Contains($"secret: '{firstSecret}'");
            await Assert.That(firstYaml).Contains(endpoint);
            await Assert.That(host.ClashControllerSecret).IsNull();
            await Assert.That(host.ClashControllerPort).IsNull();
            await Assert.That(host.BuildPreviewMihomoConfig(null)).IsNull();
            await host.OnCoreStartedAsync(first);
            await Assert.That(host.ClashControllerSecret).IsEqualTo(firstSecret);
            await Assert.That(host.ClashControllerPort).IsEqualTo(port);

            var (candidate, candidateState, candidateYaml) = await PrepareCandidate();
            var candidateSecret = candidateState.ControllerSecret!;
            await Assert.That(candidateSecret).IsNotEqualTo(firstSecret);
            await Assert.That(candidateYaml).Contains($"secret: '{candidateSecret}'");
            await Assert.That(candidateYaml).Contains(endpoint);
            await Assert.That(host.ClashControllerSecret).IsEqualTo(firstSecret);
            await Assert.That(host.ClashControllerPort).IsEqualTo(port);
            var preview = host.BuildPreviewMihomoConfig(null);
            await Assert.That(preview).IsNotNull();
            await Assert.That(preview!).Contains(endpoint).And.DoesNotContain(firstSecret).And.DoesNotContain(candidateSecret);

            // Context building for a later reload cannot replace the plan
            // already prepared for this launch.
            host.CreateTunPreCore(node, config);
            await host.OnCoreStoppedAsync();
            await Assert.That(firstState.IsAdapted).IsFalse();
            await Assert.That(firstState.ControllerSecret).IsNull();
            await Assert.That(candidateState.IsAdapted).IsTrue();
            await Assert.That(candidateState.ControllerSecret).IsEqualTo(candidateSecret);
            await Assert.That(host.ClashControllerSecret).IsNull();
            await Assert.That(host.ClashControllerPort).IsNull();
            await Assert.That(host.BuildPreviewMihomoConfig(null)).IsNull();

            await host.OnCoreStartedAsync(candidate);
            await Assert.That(host.ClashControllerSecret).IsEqualTo(candidateSecret);
            await Assert.That(host.ClashControllerPort).IsEqualTo(port);
            await Assert.That(host.BuildPreviewMihomoConfig(null)!).Contains(endpoint);

            async Task<(CoreConfigContext Context, PlanState State, string Yaml)> PrepareCandidate()
            {
                var pre = host.CreateTunPreCore(node, config)!;
                await Assert.That(store.TryGet(pre.IndexId, out var state)).IsTrue();
                await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
                var context = new CoreConfigContext { Node = pre, RunCoreType = ECoreType.mihomo, AppConfig = config };
                var result = host.GenerateMihomoConfig(context, string.Empty);
                await Assert.That(result.Success).IsTrue().Because(result.Msg ?? "no error");
                return (context, state, result.Data!.ToString()!);
            }
        }
        finally
        {
            await host.OnCoreStoppedAsync();
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task V2FlashLSettingsDefaultToSoftKillSwitchEnabled()
    {
        var item = new V2FlashLItem();
        await Assert.That(item.KillSwitchEnabled).IsTrue();
        await Assert.That(item.TunOnly).IsTrue();
        await Assert.That(item.KillSwitchHard).IsFalse();
    }

    [Test]
    public async Task HeadlessSubscriptionModeDefaultsToV2RayN()
    {
        V2FlashLHostImpl.DialogHandler = null;
        var mode = await new V2FlashLHostImpl(new PlanStore()).AskSubscriptionModeAsync(["https://example.test/sub"]);
        await Assert.That(mode).IsEqualTo(SubscriptionMode.V2RayN);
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
