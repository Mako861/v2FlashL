namespace ServiceLib.V2Flux;

public static class V2FluxSetupDefaults
{
    public static bool InitialHardKillSwitch(bool introShown, bool savedHard) => introShown && savedHard;
}
