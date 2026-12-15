using ServiceLib.V2Flux;

namespace ServiceLib.Tests.ViewModels;

public class TunStartupPolicyTests
{
    [Test]
    public async Task StartupAutoStartsOnlyWhenSwitchOnAndProfileExists()
    {
        await TunStartupPolicy.ShouldAutoStart(true, true).Should().BeTrue();
        await TunStartupPolicy.ShouldAutoStart(false, true).Should().BeFalse();
        await TunStartupPolicy.ShouldAutoStart(true, false).Should().BeFalse();
        await TunStartupPolicy.ShouldAutoStart(false, false).Should().BeFalse();
    }

    [Test]
    public async Task ReloadNeverTurnsTunOnForManagedOrStartupOff()
    {
        await TunStartupPolicy.ShouldBlockReload(false, managedProfile: true, isStartup: false).Should().BeTrue();
        await TunStartupPolicy.ShouldBlockReload(false, managedProfile: true, isStartup: true).Should().BeTrue();
        await TunStartupPolicy.ShouldBlockReload(false, managedProfile: false, isStartup: true).Should().BeTrue();
        await TunStartupPolicy.ShouldBlockReload(false, managedProfile: false, isStartup: false).Should().BeFalse();
        await TunStartupPolicy.ShouldBlockReload(true, managedProfile: true, isStartup: false).Should().BeFalse();
        await TunStartupPolicy.ShouldBlockReload(true, managedProfile: false, isStartup: true).Should().BeFalse();
    }

    [Test]
    public async Task PersistedTunPositionSurvivesLoadingOldConfig()
    {
        var config = JsonUtils.Deserialize<Config>("""{"TunModeItem":{"EnableTun":true}}""");
        await config.TunModeItem.EnableTun.Should().BeTrue();
        await config.V2FluxItem.TunOnly.Should().BeTrue();
        await config.TunModeItem.EnableTun.Should().BeTrue();
    }
}
