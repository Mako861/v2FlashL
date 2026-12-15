namespace ServiceLib.V2FlashL;

public static class V2FlashLSetupDefaults
{
    public static bool InitialHardKillSwitch(bool introShown, bool savedHard) => introShown && savedHard;
}
