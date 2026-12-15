using System.Net;
using System.Net.Sockets;
using ServiceLib.Handler.Builder;
using v2rayN.WebAPI.Contracts;
using v2rayN.WebAPI.Services;

namespace v2rayN.WebAPI.Tests;

public class CoreRestartPreflightTests
{
    [Test]
    public async Task RestartWithTunContextKeepsRunningCore()
    {
        var preflight = CoreLaunchPreflight.Validate(
            new ProfileItem(),
            CreateBuiltContext(isTunEnabled: true),
            _ => null);

        await AssertRestartRejectedWithoutStoppingCore(preflight, "tun_not_supported");
    }

    [Test]
    public async Task RestartWithInvalidContextKeepsRunningCore()
    {
        var binaryCheckCalled = false;
        var preflight = CoreLaunchPreflight.Validate(
            new ProfileItem(),
            CreateBuiltContext(valid: false),
            _ =>
            {
                binaryCheckCalled = true;
                return null;
            });

        await AssertRestartRejectedWithoutStoppingCore(preflight, "profile_validation_failed");
        await binaryCheckCalled.Should().BeFalse();
    }

    [Test]
    public async Task RestartWithMissingCoreBinaryKeepsRunningCore()
    {
        var preflight = CoreLaunchPreflight.Validate(
            new ProfileItem(),
            CreateBuiltContext(),
            coreType => OperationView.Fail("core_binary_missing", ApiMessageKeys.CoreBinaryMissing,
                new { coreType = coreType.ToString() }));

        await AssertRestartRejectedWithoutStoppingCore(preflight, "core_binary_missing");
    }

    [Test]
    public async Task RestartCandidateValidationRunsBeforeTheRunningCoreIsStopped()
    {
        var order = new List<string>();
        var preflight = CoreLaunchPreflight.Validate(
            new ProfileItem { IndexId = "profile-1" },
            CreateBuiltContext(valid: false),
            _ => null);

        var result = await CoreRestartFlow.ExecuteAsync(
            () =>
            {
                order.Add("preflight");
                return Task.FromResult(preflight);
            },
            () =>
            {
                order.Add("stop");
                return Task.CompletedTask;
            },
            () => order.Add("stopped"),
            _ =>
            {
                order.Add("launch");
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted));
            });

        await result.Code.Should().BeEqualTo("profile_validation_failed");
        await order.SequenceEqual(["preflight"]).Should().BeTrue();
    }

    [Test]
    public async Task CandidateConfigGenerationFailureIsReportedBeforeTheRunningCoreIsStopped()
    {
        var order = new List<string>();
        var preflight = new CoreLaunchPreflightResult(
            new ProfileItem { IndexId = "profile-1" },
            CreateBuiltContext(withPreSocks: true),
            OperationView.Fail("profile_config_generation_failed", ApiMessageKeys.ProfileInvalid,
                new { detail = "pre-core template rejected" }));

        var result = await CoreRestartFlow.ExecuteAsync(
            () =>
            {
                order.Add("preflight");
                return Task.FromResult(preflight);
            },
            () =>
            {
                order.Add("stop");
                return Task.CompletedTask;
            },
            () => order.Add("stopped"),
            _ =>
            {
                order.Add("launch");
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted));
            });

        await result.Code.Should().BeEqualTo("profile_config_generation_failed");
        await order.SequenceEqual(["preflight"]).Should().BeTrue();
    }

    [Test]
    public async Task CandidateConfigsAreGeneratedForEveryContextBeforeAnyLaunch()
    {
        var generated = new List<ECoreType>();
        var failure = await CoreLaunchPreflight.GenerateCandidateConfigsAsync(
            CreateBuiltContext(withPreSocks: true),
            context =>
            {
                generated.Add(context.RunCoreType);
                return Task.FromResult<OperationView?>(context.RunCoreType == ECoreType.mihomo
                    ? OperationView.Fail("profile_config_generation_failed", ApiMessageKeys.ProfileInvalid,
                        new { detail = "pre-core template rejected" })
                    : null);
            });

        await (failure is not null).Should().BeTrue();
        await failure!.Code.Should().BeEqualTo("profile_config_generation_failed");
        await generated.SequenceEqual([ECoreType.Xray, ECoreType.mihomo]).Should().BeTrue();
    }

    [Test]
    public async Task ValidRestartStopsThenLaunchesThePreflightedContext()
    {
        var profile = new ProfileItem { IndexId = "profile-1" };
        var builtContext = CreateBuiltContext();
        var preflight = CoreLaunchPreflight.Validate(profile, builtContext, _ => null);
        var events = new List<string>();
        var coreRunning = true;
        CoreConfigContextBuilderAllResult? launchedContext = null;

        var result = await CoreRestartFlow.ExecuteAsync(
            () => Task.FromResult(preflight),
            () =>
            {
                events.Add("stop");
                coreRunning = false;
                return Task.CompletedTask;
            },
            () => { },
            plan =>
            {
                events.Add("launch");
                launchedContext = plan.BuiltContext;
                coreRunning = true;
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted,
                    new { profileId = plan.Profile.IndexId }));
            });

        await events.Count.Should().BeEqualTo(2);
        await events[0].Should().BeEqualTo("stop");
        await events[1].Should().BeEqualTo("launch");
        await ReferenceEquals(launchedContext, builtContext).Should().BeTrue();
        await coreRunning.Should().BeTrue();
        await result.Success.Should().BeTrue();
        await result.MessageKey.Should().BeEqualTo(ApiMessageKeys.CoreRestarted);
    }

    [Test]
    public async Task RestartRunsPreflightStopAndLaunchInThatOrder()
    {
        var profile = new ProfileItem { IndexId = "profile-1" };
        var preflight = CoreLaunchPreflight.Validate(profile, CreateBuiltContext(), _ => null);
        var sequence = new List<string>();
        CoreLaunchPreflightResult? launchedPlan = null;

        var result = await CoreRestartFlow.ExecuteAsync(
            () =>
            {
                sequence.Add("preflight");
                return Task.FromResult(preflight);
            },
            () =>
            {
                sequence.Add("stop");
                return Task.CompletedTask;
            },
            () => sequence.Add("stopped"),
            plan =>
            {
                sequence.Add("launch");
                launchedPlan = plan;
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted,
                    new { profileId = plan.Profile.IndexId }));
            });

        await sequence.SequenceEqual(["preflight", "stop", "stopped", "launch"]).Should().BeTrue();
        await ReferenceEquals(launchedPlan, preflight).Should().BeTrue();
        await result.Success.Should().BeTrue();
    }

    [Test]
    public async Task FailedLaunchRestartsThePreviouslyValidatedProfile()
    {
        var profile = new ProfileItem { IndexId = "profile-1" };
        var preflight = CoreLaunchPreflight.Validate(profile, CreateBuiltContext(), _ => null);
        var restoreCalled = false;
        var restoredProfileId = string.Empty;
        var previousProfileRunning = false;

        var result = await CoreRestartFlow.ExecuteAsync(
            () => Task.FromResult(preflight),
            () =>
            {
                previousProfileRunning = false;
                return Task.CompletedTask;
            },
            () => { },
            _ => Task.FromResult(OperationView.Fail("core_start_failed", ApiMessageKeys.CoreStartFailed,
                new { profileId = profile.IndexId, detail = "LoadCore returned false.", processIds = Array.Empty<int>() })),
            plan =>
            {
                restoreCalled = true;
                restoredProfileId = plan.Profile.IndexId;
                previousProfileRunning = true;
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted));
            });

        await result.Success.Should().BeFalse();
        await result.Code.Should().BeEqualTo("core_start_failed");
        await result.MessageKey.Should().BeEqualTo(ApiMessageKeys.CoreStartFailed);
        await restoreCalled.Should().BeTrue();
        await restoredProfileId.Should().BeEqualTo(profile.IndexId);
        await previousProfileRunning.Should().BeTrue();
        await ((bool)DataOf(result)["previousRuntimeRestored"]!).Should().BeTrue();
        await DetailOf(result).Should().Contain("previous working profile was restarted");
    }

    [Test]
    public async Task FailedLaunchAndFailedRecoveryReportsThatTheWorkingProfileWasNotRestored()
    {
        var profile = new ProfileItem { IndexId = "profile-1" };
        var preflight = CoreLaunchPreflight.Validate(profile, CreateBuiltContext(), _ => null);

        var result = await CoreRestartFlow.ExecuteAsync(
            () => Task.FromResult(preflight),
            () => Task.CompletedTask,
            () => { },
            _ => Task.FromResult(OperationView.Fail("core_start_failed", ApiMessageKeys.CoreStartFailed,
                new { profileId = profile.IndexId, detail = "The Core process did not open its configured proxy listener." })),
            _ => Task.FromResult(OperationView.Fail("proxy_port_in_use", ApiMessageKeys.CorePortInUse,
                new { detail = "port 10808 is still in use" })));

        await result.Success.Should().BeFalse();
        await result.Code.Should().BeEqualTo("core_start_failed");
        await ((bool)DataOf(result)["previousRuntimeRestored"]!).Should().BeFalse();
        await DataOf(result)["restoreCode"].Should().BeEqualTo("proxy_port_in_use");
        await DetailOf(result).Should().Contain("previous working profile was not restored");
        await DetailOf(result).Should().Contain("port 10808 is still in use");
    }

    [Test]
    public async Task RejectedLoadCoreIsNeverReportedAsAStartedCore()
    {
        var listenerProbed = false;
        var attempt = await CoreLaunchOutcome.LoadAndConfirmAsync(
            () => Task.FromResult(false),
            () => { },
            () =>
            {
                listenerProbed = true;
                return Task.FromResult(true);
            },
            () => [123, 456]);

        await attempt.LoadSucceeded.Should().BeFalse();
        await attempt.Started.Should().BeFalse();
        await listenerProbed.Should().BeFalse();
        await attempt.FailureDetail.Should().Contain("rejected");
        await CoreLaunchOutcome.IsStarted(loadSucceeded: false, listenerOpened: true, trackedProcessCount: 1)
            .Should().BeFalse();
    }

    [Test]
    public async Task RestartWithRejectedLoadCoreRestoresThePreviousProfile()
    {
        var profile = new ProfileItem { IndexId = "profile-1" };
        var preflight = CoreLaunchPreflight.Validate(profile, CreateBuiltContext(), _ => null);
        var restoreCalled = false;

        var result = await CoreRestartFlow.ExecuteAsync(
            () => Task.FromResult(preflight),
            () => Task.CompletedTask,
            () => { },
            async _ =>
            {
                var attempt = await CoreLaunchOutcome.LoadAndConfirmAsync(
                    () => Task.FromResult(false),
                    () => { },
                    () => Task.FromResult(true),
                    () => [123]);
                return attempt.Started
                    ? OperationView.Ok(ApiMessageKeys.CoreStarted)
                    : OperationView.Fail("core_start_failed", ApiMessageKeys.CoreStartFailed,
                        new { detail = attempt.FailureDetail });
            },
            _ =>
            {
                restoreCalled = true;
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted));
            });

        await result.Success.Should().BeFalse();
        await result.Code.Should().BeEqualTo("core_start_failed");
        await restoreCalled.Should().BeTrue();
        await ((bool)DataOf(result)["previousRuntimeRestored"]!).Should().BeTrue();
        await DetailOf(result).Should().Contain("CoreManager rejected");
    }

    [Test]
    public async Task UnrelatedListenerIsReportedUnavailableByTheNormalStartPreflightProbe()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var target = new RuntimeListenerSnapshot("local", ["http", "socks"], "127.0.0.1", port);

            // With no Core owned by Web, the probe must reject the port before launch.
            var unavailableForUnrelatedOwner = await V2rayRuntime.IsProjectedListenerUnavailableAsync(
                target,
                runtimeOwned: [],
                CancellationToken.None);
            await unavailableForUnrelatedOwner.Should().BeTrue();

            // The same listener is fine while Web still owns the tracked Core process.
            var unavailableForOwnedListener = await V2rayRuntime.IsProjectedListenerUnavailableAsync(
                target,
                runtimeOwned: [target],
                CancellationToken.None);
            await unavailableForOwnedListener.Should().BeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task AssertRestartRejectedWithoutStoppingCore(
        CoreLaunchPreflightResult preflight,
        string expectedCode)
    {
        var coreRunning = true;
        var stopCalled = false;
        var launchCalled = false;

        var result = await CoreRestartFlow.ExecuteAsync(
            () => Task.FromResult(preflight),
            () =>
            {
                stopCalled = true;
                coreRunning = false;
                return Task.CompletedTask;
            },
            () => { },
            _ =>
            {
                launchCalled = true;
                return Task.FromResult(OperationView.Ok(ApiMessageKeys.CoreStarted));
            });

        await result.Code.Should().BeEqualTo(expectedCode);
        await stopCalled.Should().BeFalse();
        await launchCalled.Should().BeFalse();
        await coreRunning.Should().BeTrue();
    }

    private static IReadOnlyDictionary<string, object?> DataOf(OperationView result) =>
        (IReadOnlyDictionary<string, object?>)result.Data!;

    private static string DetailOf(OperationView result) =>
        DataOf(result)["detail"]?.ToString() ?? string.Empty;

    private static CoreConfigContextBuilderAllResult CreateBuiltContext(
        bool isTunEnabled = false,
        bool valid = true,
        bool withPreSocks = false)
    {
        var validator = valid
            ? NodeValidatorResult.Empty()
            : new NodeValidatorResult(["invalid"], []);
        return new CoreConfigContextBuilderAllResult(
            new CoreConfigContextBuilderResult(
                new CoreConfigContext
                {
                    Node = new ProfileItem(),
                    RunCoreType = ECoreType.Xray,
                    IsTunEnabled = isTunEnabled,
                },
                validator),
            withPreSocks
                ? new CoreConfigContextBuilderResult(
                    new CoreConfigContext
                    {
                        Node = new ProfileItem(),
                        RunCoreType = ECoreType.mihomo,
                    },
                    NodeValidatorResult.Empty())
                : null);
    }
}
