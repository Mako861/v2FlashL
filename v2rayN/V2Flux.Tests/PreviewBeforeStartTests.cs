using System.Diagnostics;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Handler.Data;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Entities;
using ServiceLib.V2Flux;
using V2Flux.Integration;
using YamlDotNet.RepresentationModel;

namespace V2Flux.Tests;

/// <summary>
/// TZ ED-7/ED-9/CFG-2/P2-11: the rules editor must be able to preview the
/// resulting Mihomo YAML before the first start of the active managed profile,
/// without creating a plan, binding ports, writing files or touching the
/// running pair.
/// </summary>
[NotInParallel]
public class PreviewBeforeStartTests
{
    private const string SourcePayload = """
    {"remarks":"preview source",
     "inbounds":[{"protocol":"tun","tag":"tun"}],
     "outbounds":[
       {"tag":"proxy","protocol":"vless","settings":{"address":"server.example","vnext":[{"address":"203.0.113.7","port":443,"users":[{"id":"source-secret-uuid-00000000"}]}]},"streamSettings":{}},
       {"tag":"direct","protocol":"freedom"}
     ],
     "routing":{"domainStrategy":"IPIfNonMatch","rules":[
       {"type":"field","ruleTag":"DNS-DOH","inboundTag":["dnsapp"],"outboundTag":"proxy"},
       {"type":"field","ruleTag":"sub-domain","domain":["full:sub.example.test"],"outboundTag":"proxy"},
       {"type":"field","ruleTag":"sub-ip","ip":["203.0.113.0/24"],"outboundTag":"direct"},
       {"type":"field","ruleTag":"final","network":"tcp,udp","outboundTag":"direct"}
     ]}}
    """;

    [Test]
    public async Task PreviewBeforeStartBuildsMihomoYamlWithoutRunningPlanOrMutation()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-preview-source-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            var config = TestConfig();
            config.V2FluxItem = new V2FluxItem
            {
                TunOnly = false,
                RoutingMode = "rule",
                UserRulesText = "DOMAIN,user-rule.test,DIRECT",
                GlobalRulesText = "DOMAIN,global-rule.test,DIRECT",
            };
            ConfigState.Instance.SetCurrent(config);
            var node = ManagedNode("preview-before-start", source);
            var archiveDir = Utils.GetBinConfigPath("v2flux-archive");
            var archiveBefore = SnapshotFiles(archiveDir);

            // No CreateTunPreCore, no GenerateAdaptedXrayConfig and no
            // OnCoreStarted: the preview must work from the profile source alone.
            var yaml = host.BuildPreviewMihomoConfig(node);

            await Assert.That(yaml).IsNotNull();
            await Assert.That(yaml!).Contains("# v2Flux preview config before start");
            await Assert.That(yaml).Contains("placeholders");
            await Assert.That(yaml).Contains("# profile: preview profile");
            await Assert.That(yaml).Contains("# mode: Rule");
            await Assert.That(yaml).Contains("# subscription-rules: 2 lines, skipped=1, warnings=1, incomplete=false");
            await Assert.That(yaml).Contains("# skip: Rule 0: inboundTag [dnsapp]");
            await Assert.That(yaml).Contains("# warning: routing.domainStrategy=IPIfNonMatch: explicit catch-all matches in pass 1");
            await Assert.That(yaml).Contains("# user-rules: 1");

            // Converted subscription rules, server domains and the saved user
            // rule are present, exactly like the running preview.
            await Assert.That(yaml).Contains("DOMAIN,sub.example.test,→ Xray");
            await Assert.That(yaml).Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve");
            await Assert.That(yaml).Contains("DOMAIN,user-rule.test,DIRECT");
            await Assert.That(yaml).Contains("server.example");
            await Assert.That(yaml).Contains("'MATCH,DIRECT'");

            // Source credentials never reach the preview, and the generated
            // placeholder bridge/protect/controller secrets are masked.
            await Assert.That(yaml).DoesNotContain("source-secret-uuid-00000000");
            await Assert.That(yaml).DoesNotContain("preview-");
            var masked = ReadMaskedSecrets(yaml);
            await Assert.That(masked.Secret).IsEqualTo("***");
            await Assert.That(masked.BridgeUser).IsEqualTo("***");
            await Assert.That(masked.BridgePass).IsEqualTo("***");
            await Assert.That(masked.ProtectPassword).IsEqualTo("***");

            // No plan, candidate, running state, archive or runtime file appeared.
            await Assert.That(store.TryGetRunning(out _)).IsFalse();
            await Assert.That(store.TryGet(node.IndexId, out _)).IsFalse();
            await Assert.That(host.ClashControllerSecret).IsNull();
            await Assert.That(host.ClashControllerPort).IsNull();
            await Assert.That(host.GetRunningMihomoYaml()).IsNull();
            await Assert.That(host.GetLoadedMihomoConfig()).IsNull();
            await Assert.That(host.IsCandidateRedundant(node)).IsFalse();
            await Assert.That(SnapshotFiles(archiveDir).SequenceEqual(archiveBefore)).IsTrue();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task PreviewBeforeStartGlobalVariantAppliesGlobalRulesAndOmitsSubscriptionRules()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-preview-global-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            var config = TestConfig();
            config.V2FluxItem = new V2FluxItem { TunOnly = false, RoutingMode = "rule" };
            ConfigState.Instance.SetCurrent(config);
            var node = ManagedNode("preview-global", source);

            // The Global editor preview uses Global mode even while the saved
            // routing mode is Rule (same rule as the running preview).
            var yaml = host.BuildPreviewMihomoConfig(node,
                userRulesText: "DOMAIN,user-preview.test,DIRECT",
                globalRulesText: "DOMAIN,global-preview.test,DIRECT");

            await Assert.That(yaml).IsNotNull();
            await Assert.That(yaml!).Contains("# mode: Global");
            await Assert.That(yaml).Contains("Global mode: 2 subscription lines not emitted");
            await Assert.That(yaml).Contains("#region v2Flux global rules");
            await Assert.That(yaml).Contains("DOMAIN,global-preview.test,DIRECT");
            await Assert.That(yaml).DoesNotContain("DOMAIN,sub.example.test");
            await Assert.That(yaml).DoesNotContain("DOMAIN,user-preview.test");
            await Assert.That(yaml).Contains("'MATCH,→ Xray'");
            await Assert.That(yaml).Contains("# skip: Rule 0");
            await Assert.That(yaml).Contains("# warning:");
            await Assert.That(ReadMaskedSecrets(yaml).Secret).IsEqualTo("***");

            await Assert.That(store.TryGetRunning(out _)).IsFalse();
            await Assert.That(host.GetRunningMihomoYaml()).IsNull();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task PreviewBeforeStartReturnsNullForNonManagedOrUnreadableProfiles()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-preview-valid-{Guid.NewGuid():N}.json");
        var broken = Path.Combine(Path.GetTempPath(), $"v2flux-preview-broken-{Guid.NewGuid():N}.json");
        var missing = Path.Combine(Path.GetTempPath(), $"v2flux-preview-missing-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            await File.WriteAllTextAsync(broken, "{not-json");
            ConfigState.Instance.SetCurrent(TestConfig());
            var managed = ManagedNode("managed-preview", source);
            var nonManaged = new ProfileItem
            {
                IndexId = "stock-profile",
                PreSocksPort = 0,
                ConfigType = EConfigType.Custom,
                Address = source,
            };
            var emptyAddress = new ProfileItem
            {
                IndexId = "empty-address",
                PreSocksPort = V2FluxConstants.PreSocksSentinel,
                Address = string.Empty,
            };

            await Assert.That(host.BuildPreviewMihomoConfig(nonManaged)).IsNull();
            await Assert.That(host.BuildPreviewMihomoConfig(ManagedNode("missing-source", missing))).IsNull();
            await Assert.That(host.BuildPreviewMihomoConfig(ManagedNode("broken-source", broken))).IsNull();
            await Assert.That(host.BuildPreviewMihomoConfig(emptyAddress)).IsNull();
            // Sanity check: the same profile with a readable source still previews.
            await Assert.That(host.BuildPreviewMihomoConfig(managed)).IsNotNull();

            await Assert.That(store.TryGetRunning(out _)).IsFalse();
            await Assert.That(store.TryGet(managed.IndexId, out _)).IsFalse();
            await Assert.That(host.ClashControllerSecret).IsNull();
            await Assert.That(host.GetRunningMihomoYaml()).IsNull();
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
            File.Delete(broken);
        }
    }

    [Test]
    public async Task PreviewBeforeStartDoesNotMutateRunningPlanOrArchive()
    {
        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-preview-running-{Guid.NewGuid():N}.json");
        var store = new PlanStore();
        var host = new V2FluxHostImpl(store);
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            var config = TestConfig();
            config.V2FluxItem = new V2FluxItem
            {
                TunOnly = false,
                RoutingMode = "rule",
                UserRulesText = "DOMAIN,user-rule.test,DIRECT",
            };
            ConfigState.Instance.SetCurrent(config);
            var node = ManagedNode("preview-running-plan", source);
            var pre = host.CreateTunPreCore(node, config)!;
            await Assert.That(host.GenerateAdaptedXrayConfig(node, string.Empty).Success).IsTrue();
            var context = new CoreConfigContext { Node = pre, RunCoreType = ECoreType.mihomo, AppConfig = config };
            await Assert.That(host.GenerateMihomoConfig(context, string.Empty).Success).IsTrue();
            await host.OnCoreStartedAsync(context);

            await Assert.That(store.TryGetRunning(out var runningBefore)).IsTrue();
            var secretBefore = host.ClashControllerSecret;
            var controllerPortBefore = host.ClashControllerPort;
            var bridgePortBefore = host.RunningBridgePort;
            var protectPortBefore = host.RunningProtectPort;
            var runningYamlBefore = host.GetRunningMihomoYaml();
            var loadedBefore = host.GetLoadedMihomoConfig()!;
            var adaptedBefore = runningBefore.AdaptedXrayJson;
            var convertedBefore = runningBefore.Converted.Lines.ToArray();
            var serversBefore = runningBefore.ServerDomainsOrIps.ToArray();
            var archiveDir = Utils.GetBinConfigPath("v2flux-archive");
            var archiveBefore = SnapshotFiles(archiveDir);
            var other = ManagedNode("preview-other-profile", source, "other profile");

            // A pre-start preview for another managed profile must not touch the
            // running pair, its in-memory plan, the candidate store or the archive.
            var yaml = host.BuildPreviewMihomoConfig(other, userRulesText: "DOMAIN,preview-other.test,DIRECT");

            await Assert.That(yaml).IsNotNull();
            await Assert.That(yaml!).Contains("DOMAIN,preview-other.test,DIRECT");
            await Assert.That(yaml).Contains("# placeholder ports: bridge=");
            // Preview placeholders never reuse the live controller secret/ports.
            await Assert.That(yaml).DoesNotContain(secretBefore!);
            await Assert.That(yaml).DoesNotContain($"controller={controllerPortBefore}");
            await Assert.That(host.ClashControllerSecret).IsEqualTo(secretBefore);
            await Assert.That(host.ClashControllerPort).IsEqualTo(controllerPortBefore);
            await Assert.That(host.RunningBridgePort).IsEqualTo(bridgePortBefore);
            await Assert.That(host.RunningProtectPort).IsEqualTo(protectPortBefore);
            await Assert.That(host.GetRunningMihomoYaml()).IsEqualTo(runningYamlBefore);
            await Assert.That(host.GetLoadedMihomoConfig()!.Content).IsEqualTo(loadedBefore.Content);
            await Assert.That(host.IsCandidateRedundant(other)).IsFalse();
            await Assert.That(store.TryGet(other.IndexId, out _)).IsFalse();
            await Assert.That(store.TryGetRunning(out var runningAfter)).IsTrue();
            await Assert.That(ReferenceEquals(runningBefore, runningAfter)).IsTrue();
            await Assert.That(runningAfter.AdaptedXrayJson).IsEqualTo(adaptedBefore);
            await Assert.That(runningAfter.Converted.Lines.SequenceEqual(convertedBefore)).IsTrue();
            await Assert.That(runningAfter.ServerDomainsOrIps.SequenceEqual(serversBefore)).IsTrue();
            await Assert.That(runningAfter.ControllerSecret).IsEqualTo(secretBefore);
            await Assert.That(runningAfter.Plan.BridgePort).IsEqualTo(bridgePortBefore);
            await Assert.That(runningAfter.Plan.ProtectPort).IsEqualTo(protectPortBefore);
            await Assert.That(SnapshotFiles(archiveDir).SequenceEqual(archiveBefore)).IsTrue();
        }
        finally
        {
            await host.OnCoreStoppedAsync();
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
        }
    }

    [Test]
    public async Task PreviewBeforeStartIsSafeWithNoopHost()
    {
        var oldHost = V2FluxHost.Current;
        try
        {
            V2FluxHost.Reset();
            var node = ManagedNode("noop-preview", "/tmp/does-not-matter.json");
            // The unregistered host must keep stock behavior and never throw.
            await Assert.That(V2FluxHost.Current.BuildPreviewMihomoConfig(node)).IsNull();
            await Assert.That(V2FluxHost.Current.BuildPreviewMihomoConfig(node, "DOMAIN,x.test,DIRECT")).IsNull();
        }
        finally
        {
            V2FluxHost.Current = oldHost;
        }
    }

    [Test]
    public async Task PreStartPreviewYamlPassesMihomoValidationWhenAvailable()
    {
        var executable = OperatingSystem.IsWindows() ? "mihomo.exe" : "mihomo";
        var binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../_ai_tmp/bin", executable));
        Skip.When(!File.Exists(binary), "Mihomo validation binary not installed.");

        var oldConfig = ConfigState.Instance.Current;
        var source = Path.Combine(Path.GetTempPath(), $"v2flux-preview-mihomo-{Guid.NewGuid():N}.json");
        var temp = Path.Combine(Path.GetTempPath(), $"v2flux-preview-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(source, SourcePayload);
            ConfigState.Instance.SetCurrent(TestConfig());
            var yaml = new V2FluxHostImpl(new PlanStore()).BuildPreviewMihomoConfig(ManagedNode("preview-mihomo", source));
            await Assert.That(yaml).IsNotNull();
            await File.WriteAllTextAsync(temp, yaml);
            using var process = Process.Start(new ProcessStartInfo(binary)
            {
                ArgumentList = { "-t", "-d", Path.GetDirectoryName(binary)!, "-f", temp },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Assert.That(process.ExitCode).IsEqualTo(0).Because(stdout + stderr);
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
            File.Delete(source);
            File.Delete(temp);
        }
    }

    private static ProfileItem ManagedNode(string indexId, string address, string remarks = "preview profile") => new()
    {
        IndexId = indexId,
        Remarks = remarks,
        PreSocksPort = V2FluxConstants.PreSocksSentinel,
        ConfigType = EConfigType.Custom,
        Address = address,
    };

    private static Config TestConfig() => new()
    {
        TunModeItem = new TunModeItem
        {
            Stack = "mixed",
            StrictRoute = true,
            Mtu = 9000,
            DnsMode = "fake-ip",
            RouteExcludeAddress = [],
        },
    };

    private static (string? Secret, string? BridgeUser, string? BridgePass, string? ProtectPassword) ReadMaskedSecrets(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = (YamlMappingNode)stream.Documents.Single().RootNode;
        var secret = ((YamlScalarNode)root.Children[new YamlScalarNode("secret")]).Value;
        var proxy = (YamlMappingNode)((YamlSequenceNode)root.Children[new YamlScalarNode("proxies")]).Children[0];
        var user = ((YamlScalarNode)proxy.Children[new YamlScalarNode("username")]).Value;
        var pass = ((YamlScalarNode)proxy.Children[new YamlScalarNode("password")]).Value;
        var protect = (YamlMappingNode)((YamlSequenceNode)root.Children[new YamlScalarNode("listeners")]).Children[0];
        var protectPassword = ((YamlScalarNode)protect.Children[new YamlScalarNode("password")]).Value;
        return (secret, user, pass, protectPassword);
    }

    private static string[] SnapshotFiles(string directory)
        => Directory.Exists(directory)
            ? Directory.GetFiles(directory)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    return $"{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                })
                .ToArray()
            : [];
}
