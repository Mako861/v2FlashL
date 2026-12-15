using ServiceLib.V2FlashL;
using ServiceLib.Models.Configs;

namespace ServiceLib.Tests.Handler;

public class V2FlashLSetupDefaultsTests
{
    [Test]
    public async Task InitialHardRequiresCompletedIntroAndSavedChoice()
    {
        await V2FlashLSetupDefaults.InitialHardKillSwitch(false, false).Should().BeFalse();
        await V2FlashLSetupDefaults.InitialHardKillSwitch(false, true).Should().BeFalse();
        await V2FlashLSetupDefaults.InitialHardKillSwitch(true, true).Should().BeTrue();
        await V2FlashLSetupDefaults.InitialHardKillSwitch(true, false).Should().BeFalse();
    }

    [Test]
    public async Task NewConfigEnablesSoftButNotHard()
    {
        var item = new V2FlashLItem();
        await item.KillSwitchEnabled.Should().BeTrue();
        await item.KillSwitchHard.Should().BeFalse();
    }
}
