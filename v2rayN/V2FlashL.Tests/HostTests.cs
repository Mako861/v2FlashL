using ServiceLib.Manager;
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
using V2FlashL.KillSwitch;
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

            await Assert.That(store.TryGet(pre.IndexId, out var state)).IsTrue();
            var archive = ServiceLib.Common.Utils.GetBinConfigPath("v2flashl-archive");
            var archivedXray = await File.ReadAllTextAsync(Path.Combine(archive, "latest-config.json"));
            var archivedMihomo = await File.ReadAllTextAsync(Path.Combine(archive, "latest-configPre.yaml"));
            await Assert.That(archivedXray).IsEqualTo(V2FlashLHostImpl.SanitizeArchiveContent("config", json.ToJsonString()));
            await Assert.That(archivedMihomo).IsEqualTo(V2FlashLHostImpl.SanitizeArchiveContent("configPre", yaml));
            await Assert.That(archivedXray).DoesNotContain(state.Plan.BridgePass).And.DoesNotContain(state.Plan.ProtectKeyBase64);
            await Assert.That(archivedMihomo).DoesNotContain(state.Plan.BridgePass).And.DoesNotContain(state.Plan.ProtectKeyBase64)
                .And.DoesNotContain(state.ControllerSecret!);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Test]
    public async Task SanitizeArchiveJsonMasksCredentialsAndPreservesShapeAndOtherTypes()
    {
        const string input = """
            {
              "password":"top-password","secret":"controller-token","id":"stable-id","key":"label","username":"my-user",
              "outbounds":[{"settings":{
                "id":"d129aa1e-4e51-46d8-9d8d-fc438d89615f","secretKey":"wg-secret",
                "vnext":[{"address":"example.test","port":443,"users":[{"id":"fe35897f-a0de-4e24-a727-98eb057ed0ab","key":"user-key","level":0}]}],
                "peers":[{"publicKey":"wg-public","preSharedKey":"wg-shared"}],
                "accounts":[{"user":"bridge-user","pass":"bridge-password"}],"auth":[{"username":"auth-user","token":"auth-value"},"another-token"]
              },"streamSettings":{"realitySettings":{"privateKey":"reality-private","public-key":"reality-public"}}}],
              "ss":{"key":"ss-key"},"wireguard":{"key":"wg-key","psk":"wg-psk","private-key":"wg-private"},
              "dns":{"key":"retained-key","enable":true,"nameservers":["1.1.1.1",null]}
            }
            """;
        var expected = JsonNode.Parse("""
            {
              "password":"***","secret":"***","id":"stable-id","key":"label","username":"my-user",
              "outbounds":[{"settings":{
                "id":"***","secretKey":"***",
                "vnext":[{"address":"example.test","port":443,"users":[{"id":"***","key":"***","level":0}]}],
                "peers":[{"publicKey":"***","preSharedKey":"***"}],
                "accounts":[{"user":"bridge-user","pass":"***"}],"auth":[{"username":"auth-user","token":"***"},"***"]
              },"streamSettings":{"realitySettings":{"privateKey":"***","public-key":"***"}}}],
              "ss":{"key":"***"},"wireguard":{"key":"***","psk":"***","private-key":"***"},
              "dns":{"key":"retained-key","enable":true,"nameservers":["1.1.1.1",null]}
            }
            """);

        var sanitized = V2FlashLHostImpl.SanitizeArchiveContent("config", input);

        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(sanitized), expected)).IsTrue();
        await Assert.That(sanitized).DoesNotContain("bridge-password").And.DoesNotContain("d129aa1e-4e51-46d8-9d8d-fc438d89615f");
    }

    [Test]
    public async Task SanitizeArchiveJsonMasksTransportHeadersAndCertificateKeys()
    {
        const string input = """
            {"outbounds":[{"streamSettings":{
              "wsSettings":{"headers":{"Authorization":"Bearer hdr-secret","Cookie":["sid=cookie-secret"],"user":"hdr-user-secret","username":"hdr-username-secret"}},
              "tlsSettings":{"certificates":[{"certificate":["public-cert"],"key":["pem-key-secret"]}]}
            }}]}
            """;
        var sanitized = V2FlashLHostImpl.SanitizeArchiveContent("config", input);

        await Assert.That(sanitized).DoesNotContain("hdr-secret").And.DoesNotContain("cookie-secret").And.DoesNotContain("pem-key-secret")
            .And.DoesNotContain("hdr-user-secret").And.DoesNotContain("hdr-username-secret");
        await Assert.That(sanitized).Contains("public-cert");
        await Assert.That(JsonNode.Parse(sanitized)).IsNotNull();
    }

    [Test]
    public async Task SanitizeArchiveYamlMasksCredentialsWithoutChangingLayout()
    {
        var input = """
            secret: 'controller#token'  # controller
            listeners:
              - name: protect
                password: 'protect''password'
            proxies:
              - "uuid": proxy-user-id
                username: 'bridge-user'
                password: "bridge\"password"
                private-key: wg-private
                public-key: 'wg-public'
            dns:
              auth: resolver-auth
              enable: true
              nameserver:
                - 'https://1.1.1.1/dns-query'
            """.ReplaceLineEndings("\r\n");
        var expected = """
            secret: '***'  # controller
            listeners:
              - name: protect
                password: '***'
            proxies:
              - "uuid": '***'
                username: 'bridge-user'
                password: "***"
                private-key: '***'
                public-key: '***'
            dns:
              auth: '***'
              enable: true
              nameserver:
                - 'https://1.1.1.1/dns-query'
            """.ReplaceLineEndings("\r\n");

        var sanitized = V2FlashLHostImpl.SanitizeArchiveContent("configPre", input);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(sanitized));

        await Assert.That(sanitized).IsEqualTo(expected);
        await Assert.That(yaml.Documents).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments("")]
    [Arguments("{\"password\":\"truncated-secret")]
    [Arguments("\"truncated-secret\"")]
    [Arguments("{\"\\uD800\":\"truncated-secret\"}")]
    public async Task SanitizeArchiveJsonDiscardsEmptyOrUnusableInput(string input)
    {
        var sanitized = V2FlashLHostImpl.SanitizeArchiveContent("config", input);

        await Assert.That(sanitized).DoesNotContain("truncated-secret");
        await Assert.That(JsonNode.Parse(sanitized)!["archive"]!.GetValue<string>()).IsEqualTo("***");
    }

    [Test]
    public async Task ReloadKeepsStableControllerCredentialsAcrossCandidates()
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
            // One random controller secret per app run: Mihomo ignores a
            // changed secret during hot reload, so the candidate must keep the
            // running secret for in-place mode/rules/profile switches.
            await Assert.That(candidateSecret).IsEqualTo(firstSecret);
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

    private const string UnexpectedExit = "unexpected-core-exit";

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public Task CrashKeepsTheGuardOnStopOnlyWhenBothSettingsAreOn(bool enabled, bool hard)
        => WithTestGuardAsync(async (host, guard, settings) =>
        {
            settings.KillSwitchEnabled = enabled;
            settings.KillSwitchHard = hard;
            await host.OnCoreFailedAsync(UnexpectedExit);
            await host.OnCoreStoppedAsync();
            await Assert.That(guard.ArmCalls).IsEqualTo(enabled && hard ? 1 : 0);
            await Assert.That(guard.IsArmed).IsEqualTo(enabled && hard);

            // Even if settings were changed directly, a crash with both OFF
            // must remove the existing guard rather than keeping it on stop.
            settings.KillSwitchEnabled = false;
            settings.KillSwitchHard = false;
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.IsArmed).IsFalse();
            await Assert.That(guard.DisarmCalls).IsEqualTo(enabled && hard ? 1 : 0);
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task QueuedCrashCannotRearmAfterOffOrShutdown(bool shutdown)
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            guard.Recover = () => release.Task;
            var holdGate = host.RecoverEgressGuardAsync();
            var crash = host.OnCoreFailedAsync(UnexpectedExit);
            var disarm = shutdown ? host.OnAppClosingAsync() : host.SetKillSwitchAsync(false);
            try
            {
                await Assert.That(crash.IsCompleted).IsFalse();
                await Assert.That(disarm.IsCompleted).IsFalse();
                // Re-enabling does not revive work queued before OFF. It also
                // cannot override shutdown, even for later crashes.
                await host.SetKillSwitchAsync(true);
            }
            finally
            {
                release.SetResult();
                await Task.WhenAll(holdGate, crash, disarm);
            }
            await Assert.That(guard.ArmCalls).IsEqualTo(0);
            await Assert.That(guard.DisarmCalls).IsEqualTo(1);
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.ArmCalls).IsEqualTo(shutdown ? 0 : 1);
        });

    [Test]
    public Task CrashDuringExplicitDisarmCannotRearmWhenItFinishes()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            guard.BeforeDisarm = () => release.Task;
            var disarm = host.DisarmHardKillSwitchAsync();
            var crash = host.OnCoreFailedAsync(UnexpectedExit);
            try
            {
                await Assert.That(crash.IsCompleted).IsFalse();
            }
            finally
            {
                release.SetResult();
                await Task.WhenAll(disarm, crash);
            }
            await Assert.That((await disarm).Success).IsTrue();
            await Assert.That(guard.ArmCalls).IsEqualTo(0);
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
        });

    [Test]
    public Task SettingsOffDuringInFlightArmDisarmsBeforeTheCrashCallbackReturns()
        => WithTestGuardAsync(async (host, guard, settings) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            guard.BeforeArm = () => release.Task;
            var crash = host.OnCoreFailedAsync(UnexpectedExit);
            // Mimic the dialog that writes the hard setting directly. It may
            // see IsArmed == false until the platform arm operation completes.
            settings.KillSwitchHard = false;
            release.SetResult();
            await crash;
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
            await Assert.That(guard.DisarmCalls).IsEqualTo(1);
            await Assert.That(host.IsHardKillSwitchArmed).IsFalse();
        });

    [Test]
    public Task FailedDisarmReturnsFailureAndLeavesTheGuardEligibleForRetryOnStop()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            await host.OnCoreFailedAsync(UnexpectedExit);
            guard.FailDisarm = true;
            var disarm = await host.DisarmHardKillSwitchAsync();
            await Assert.That(disarm.Success).IsFalse();
            await Assert.That(disarm.Msg!).Contains("test removal failed");
            await Assert.That(host.IsHardKillSwitchArmed).IsTrue();

            guard.FailDisarm = false;
            await host.OnCoreStoppedAsync();
            await Assert.That(guard.DisarmCalls).IsEqualTo(2);
            await Assert.That(host.IsHardKillSwitchArmed).IsFalse();
            await Assert.That(host.EgressGuardStatus).IsNull();
        });

    [Test]
    public Task ShutdownWaitsForInFlightArmAndPreservesADisarmFailure()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            guard.BeforeArm = () => release.Task;
            var crash = host.OnCoreFailedAsync(UnexpectedExit);
            guard.FailDisarm = true;
            var shutdown = host.OnAppClosingAsync();
            try
            {
                await Assert.That(guard.DisarmCalls).IsEqualTo(0);
            }
            finally
            {
                release.SetResult();
                await Task.WhenAll(crash, shutdown);
            }
            await Assert.That(guard.DisarmCalls).IsEqualTo(1);
            await Assert.That(host.IsHardKillSwitchArmed).IsTrue();
            await Assert.That(host.EgressGuardStatus!).Contains("test removal failed");

            guard.FailDisarm = false;
            await host.OnCoreStoppedAsync();
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
            await Assert.That(host.IsHardKillSwitchArmed).IsFalse();
        });

    [Test]
    public Task TunLostArmsTheGuardWhenHardEnabled()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            await host.OnCoreFailedAsync("tun-lost");
            await host.OnCoreStoppedAsync();
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
            await Assert.That(guard.IsArmed).IsTrue();
            await host.DisarmHardKillSwitchAsync();
        });

    [Test]
    public Task NonArmFailureKeepsAnAlreadyArmedGuardAndDoesNotArmWhenIdle()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            // start-failed before any tunnel exists must not arm a new guard.
            await host.OnCoreFailedAsync("start-failed");
            await Assert.That(guard.ArmCalls).IsEqualTo(0);
            await Assert.That(guard.IsArmed).IsFalse();

            // Once armed by a real failure, an unstable start/rejected reload
            // must not disarm it.
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.IsArmed).IsTrue();
            var disarms = guard.DisarmCalls;
            await host.OnCoreFailedAsync("start-failed");
            await Assert.That(guard.IsArmed).IsTrue();
            await Assert.That(guard.DisarmCalls).IsEqualTo(disarms);
            await host.OnCoreFailedAsync("unstable-start");
            await Assert.That(guard.IsArmed).IsTrue();
            await Assert.That(guard.DisarmCalls).IsEqualTo(disarms);
            await host.DisarmHardKillSwitchAsync();
        });

    [Test]
    public Task StartingNonManagedProfileClearsAnArmedGuard()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            await host.OnCoreFailedAsync(UnexpectedExit);
            await Assert.That(guard.IsArmed).IsTrue();
            await host.OnCoreStartedAsync(null);
            await Assert.That(guard.IsArmed).IsFalse();
        });

    [Test]
    public Task TransitionGuardArmsOnlyWhenHardEnabledAndSurvivesStopUntilSuccess()
        => WithTestGuardAsync(async (host, guard, settings) =>
        {
            var armed = await host.ArmTransitionGuardAsync();
            await Assert.That(armed.Success).IsTrue();
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
            await Assert.That(guard.IsArmed).IsTrue();

            // StopPair during a full reload must keep the transition guard...
            await host.OnCoreStoppedAsync();
            await Assert.That(guard.IsArmed).IsTrue();

            // ...and a successful start (managed or stock) removes it.
            await host.OnCoreStartedAsync(null);
            await Assert.That(guard.IsArmed).IsFalse();

            // Soft mode never arms a transition guard.
            settings.KillSwitchEnabled = false;
            var soft = await host.ArmTransitionGuardAsync();
            await Assert.That(soft.Success).IsTrue();
            await Assert.That(guard.ArmCalls).IsEqualTo(1);
            await Assert.That(guard.IsArmed).IsFalse();
        });

    [Test]
    public Task TransitionGuardFailureIsReportedAndKeepsTheOldPairSafe()
        => WithTestGuardAsync(async (host, guard, _) =>
        {
            guard.FailArm = true;
            var result = await host.ArmTransitionGuardAsync();
            await Assert.That(result.Success).IsFalse();
            await Assert.That(result.Msg!).Contains("test arm failed");
            await Assert.That(guard.IsArmed).IsFalse();
        });

    [Test]
    public async Task ShowErrorAsyncInvokesTheRegisteredDialogHandler()
    {
        var oldHandler = V2FlashLHostImpl.ErrorDialogHandler;
        string? shown = null;
        try
        {
            V2FlashLHostImpl.ErrorDialogHandler = message =>
            {
                shown = message;
                return Task.CompletedTask;
            };
            var host = new V2FlashLHostImpl(new PlanStore());
            await host.ShowErrorAsync("hot-switch failed");
        }
        finally
        {
            V2FlashLHostImpl.ErrorDialogHandler = oldHandler;
        }
        await Assert.That(shown).IsEqualTo("hot-switch failed");
    }

    [Test]
    public async Task ConfigRollbackRestorePutsTheOldConfigBackBeforeRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"v2fl-rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.yaml");
        var candidate = Path.Combine(dir, "config.candidate");
        try
        {
            await File.WriteAllTextAsync(target, "old-config");
            var rollback = new CoreManager.ConfigRollback(target);
            await File.WriteAllTextAsync(candidate, "new-config");
            rollback.InstallCandidate(candidate);
            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("new-config");

            await Assert.That(rollback.Restore()).IsTrue();
            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("old-config");

            // Finish(false) after a successful restore must not delete the
            // restored old config.
            rollback.Finish(started: false);
            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("old-config");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task WithTestGuardAsync(Func<V2FlashLHostImpl, TestGuard, V2FlashLItem, Task> test)
    {
        var oldConfig = ConfigState.Instance.Current;
        var settings = new V2FlashLItem { KillSwitchEnabled = true, KillSwitchHard = true };
        var guard = new TestGuard();
        var host = new V2FlashLHostImpl(new PlanStore(), guard, () => { }, () => Task.CompletedTask);
        try
        {
            ConfigState.Instance.SetCurrent(new Config { V2FlashLItem = settings });
            await test(host, guard, settings);
        }
        finally
        {
            ConfigState.Instance.SetCurrent(oldConfig);
        }
    }

    private sealed class TestGuard : IEgressGuard
    {
        public string PlatformName => "test";
        public bool IsArmed { get; private set; }
        public int ArmCalls { get; private set; }
        public int DisarmCalls { get; private set; }
        public Func<Task>? Recover { get; set; }
        public Func<Task>? BeforeArm { get; set; }
        public Func<Task>? BeforeDisarm { get; set; }
        public bool FailDisarm { get; set; }
        public bool FailArm { get; set; }

        public async Task<EgressGuardResult> RecoverStaleAsync()
        {
            if (Recover is not null) await Recover();
            return EgressGuardResult.Success();
        }

        public async Task<EgressGuardResult> ArmAsync(EgressGuardOptions options)
        {
            ArmCalls++;
            if (BeforeArm is not null) await BeforeArm();
            if (FailArm) return EgressGuardResult.Failure("test arm failed");
            IsArmed = true;
            return EgressGuardResult.Success();
        }

        public async Task<EgressGuardResult> DisarmAsync()
        {
            DisarmCalls++;
            if (BeforeDisarm is not null) await BeforeDisarm();
            if (FailDisarm) return EgressGuardResult.Failure("test removal failed");
            IsArmed = false;
            return EgressGuardResult.Success();
        }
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
