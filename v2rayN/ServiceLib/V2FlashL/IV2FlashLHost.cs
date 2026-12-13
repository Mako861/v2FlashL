namespace ServiceLib.V2FlashL;

/// <summary>
/// Subscription format chosen by the user when adding a subscription.
/// </summary>
public enum SubscriptionMode
{
    V2RayN = 0,
    V2FlashL = 1
}

/// <summary>
/// Thin integration contract between v2RayN and the v2FlashL implementation.
/// The contract lives in ServiceLib so upstream code can call it without a
/// circular project reference. The implementation is registered by the UI at
/// startup; when it is not registered, the no-op host keeps stock v2RayN
/// behavior.
/// </summary>
public interface IV2FlashLHost
{
    bool IsEnabled { get; }
    bool KillSwitchEnabled { get; }

    /// <summary>
    /// Random per-run secret for the Mihomo controller API. Null when no managed
    /// plan is active. Never log or export this value.
    /// </summary>
    string? ClashControllerSecret { get; }

    /// <summary>Controller port of the current managed plan, or null for stock cores.</summary>
    int? ClashControllerPort { get; }

    /// <summary>Publishes the prepared plan for the started managed pre-core, if any.</summary>
    Task OnCoreStartedAsync(CoreConfigContext? managedPreContext);
    Task OnCoreStoppedAsync();

    /// <summary>
    /// Called when a running core fails unexpectedly or startup fails. Intended
    /// for fail-closed handling (stop both cores, arm the egress guard). The
    /// reason must already be sanitized by the caller.
    /// </summary>
    Task OnCoreFailedAsync(string reason);
    Task SetKillSwitchAsync(bool enabled);
    Task<RetResult> ExportDiagnosticLogAsync();

    /// <summary>True when the profile belongs to a v2FlashL subscription.</summary>
    bool IsV2FlashL(ProfileItem node);

    /// <summary>
    /// Asks the user which subscription format to use. Returns null when the
    /// user cancels or when no UI is available.
    /// </summary>
    Task<SubscriptionMode?> AskSubscriptionModeAsync(IReadOnlyList<string> urls);

    /// <summary>
    /// Creates the synthetic pre-core profile that runs Mihomo TUN. Returns
    /// null for profiles that must keep the stock behavior.
    /// </summary>
    ProfileItem? CreateTunPreCore(ProfileItem node, Config config);

    /// <summary>
    /// Returns the adapted Xray configuration in RetResult.Data. The caller writes
    /// it to <paramref name="fileName"/> after checking success.
    /// </summary>
    RetResult GenerateAdaptedXrayConfig(ProfileItem node, string fileName);

    /// <summary>
    /// Returns the Mihomo configuration in RetResult.Data. The caller writes it to
    /// <paramref name="fileName"/>.
    /// </summary>
    RetResult GenerateMihomoConfig(CoreConfigContext preContext, string fileName);

    /// <summary>
    /// Returns a preview of the Mihomo configuration for the currently running
    /// plan, using the supplied user rules text. Null when no plan is active.
    /// </summary>
    string? BuildPreviewMihomoConfig(string? userRulesText);

    /// <summary>True when the application works only in TUN mode.</summary>
    bool IsTunOnlyMode { get; }

    /// <summary>True when the process can create a TUN device (admin/root/sudo).</summary>
    bool CanStartTun { get; }

    /// <summary>True when the OS-level egress guard (hard kill switch) is armed.</summary>
    bool IsHardKillSwitchArmed { get; }

    /// <summary>Human-readable state of the OS egress guard, already sanitized.</summary>
    string? EgressGuardStatus { get; }

    /// <summary>Disarms the OS egress guard immediately (button / app exit).</summary>
    Task<RetResult> DisarmHardKillSwitchAsync();

    /// <summary>Removes rules left by a previous crashed run; call once at startup.</summary>
    Task RecoverEgressGuardAsync();

    /// <summary>Called when the application is really exiting.</summary>
    Task OnAppClosingAsync();

    /// <summary>Version shown in the UI, for example 8.0.4-01.</summary>
    string DisplayVersion { get; }

    /// <summary>Version used by the updater, for example 8.0.4.1.</summary>
    string UpdateVersion { get; }
}
