namespace ServiceLib.V2Flux;

/// <summary>
/// Pure policy for the persisted TUN switch. The switch position is the user's
/// last choice: ON restores TUN (and starts the selected VPN profile) at
/// launch; OFF keeps the app off without prompting for privileges or starting
/// a managed profile. The same rules apply in TUN-only and stock modes.
/// </summary>
public static class TunStartupPolicy
{
    /// <summary>Whether the app should auto-start a selected profile at launch.</summary>
    public static bool ShouldAutoStart(bool persistedEnableTun, bool hasProfile)
        => persistedEnableTun && hasProfile;

    /// <summary>
    /// Whether a Reload must be refused instead of silently enabling TUN for a
    /// managed profile. Only an explicit profile activation or the TUN switch
    /// may turn TUN on; settings/rules/F5 reloads and startup-OFF never do.
    /// </summary>
    public static bool ShouldBlockReload(bool persistedEnableTun, bool managedProfile, bool isStartup)
        => !persistedEnableTun && (isStartup || managedProfile);
}
