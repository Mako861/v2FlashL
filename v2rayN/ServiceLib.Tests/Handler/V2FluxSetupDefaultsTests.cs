using ServiceLib.V2Flux;
using ServiceLib.Models.Configs;

namespace ServiceLib.Tests.Handler;

public class V2FluxSetupDefaultsTests
{
    [Test]
    public async Task InitialHardRequiresCompletedIntroAndSavedChoice()
    {
        await V2FluxSetupDefaults.InitialHardKillSwitch(false, false).Should().BeFalse();
        await V2FluxSetupDefaults.InitialHardKillSwitch(false, true).Should().BeFalse();
        await V2FluxSetupDefaults.InitialHardKillSwitch(true, true).Should().BeTrue();
        await V2FluxSetupDefaults.InitialHardKillSwitch(true, false).Should().BeFalse();
    }

    [Test]
    public async Task NewConfigEnablesSoftButNotHard()
    {
        var item = new V2FluxItem();
        await item.KillSwitchEnabled.Should().BeTrue();
        await item.KillSwitchHard.Should().BeFalse();
    }
}
