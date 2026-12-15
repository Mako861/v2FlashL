namespace ServiceLib.V2Flux;

/// <summary>
/// Subscription format chosen by the user when adding a subscription.
/// </summary>
public enum SubscriptionMode
{
    V2RayN = 0,
    V2Flux = 1
}

/// <summary>
/// Snapshot of a configuration currently loaded by a running core. Content is
/// already masked for display and must never contain raw secrets.
/// </summary>
public sealed record LoadedCoreConfig(
    string Core,
    string Content,
    string Source,
    DateTimeOffset CapturedAtUtc,
    string? Mode = null,
    IReadOnlyList<string>? Notes = null,
    string? FilePath = null,
    string? ProfileName = null,
    string? PlanHash = null,
    bool HotReloaded = false);

/// <summary>
/// Thin integration contract between v2RayN and the v2Flux implementation.
/// The contract lives in ServiceLib so upstream code can call it without a
/// circular project reference. The implementation is registered by the UI at
/// startup; when it is not registered, the no-op host keeps stock v2RayN
/// behavior.
/// </summary>
public interface IV2FluxHost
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

    /// <summary>Bridge port of the currently running managed plan (for hot-switch rollback).</summary>
    int? RunningBridgePort { get; }

    /// <summary>Protect-listener port of the currently running managed plan.</summary>
    int? RunningProtectPort { get; }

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

    /// <summary>True when the profile belongs to a v2Flux subscription.</summary>
    bool IsV2Flux(ProfileItem node);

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

    /// <summary>
    /// Returns a pre-start preview of the Mihomo configuration for the supplied
    /// managed profile. The source is converted in memory without creating a
    /// plan, binding ports, writing archive/runtime files or touching a running
    /// pair; ports and bridge/protect/controller credentials are placeholders
    /// and secrets are masked. Null for non-managed profiles, missing or
    /// unreadable sources, and conversion failures.
    /// </summary>
    string? BuildPreviewMihomoConfig(ProfileItem node, string? userRulesText = null, string? globalRulesText = null);

    /// <summary>
    /// Snapshot of the Mihomo configuration currently loaded by the running
    /// managed pair (including the last successful hot-reload). Null when no
    /// managed pair is running. Secrets are masked.
    /// </summary>
    LoadedCoreConfig? GetLoadedMihomoConfig();

    /// <summary>
    /// Snapshot of the adapted Xray configuration currently loaded by the
    /// running managed pair. Null when no managed pair is running. Secrets are masked.
    /// </summary>
    LoadedCoreConfig? GetLoadedXrayConfig();

    /// <summary>
    /// Raw YAML of the currently running Mihomo configuration for in-memory
    /// rollback of a failed profile hot-switch. Secrets are NOT masked: never
    /// display, log or export this value. Null when no managed pair is running.
    /// </summary>
    string? GetRunningMihomoYaml();

    /// <summary>
    /// Called after a failed profile hot-switch was rolled back to the old pair;
    /// updates the "loaded at" metadata so the UI does not show stale load times.
    /// </summary>
    void OnHotSwitchRolledBack();

    /// <summary>
    /// True when the prepared candidate plan is semantically identical to the
    /// currently running managed pair (same profile, rules, mode, TUN, user and
    /// global rules). Such a reload must not restart or hot-switch anything.
    /// </summary>
    bool IsCandidateRedundant(ProfileItem preNode);

    /// <summary>Removes the prepared candidate plan without touching the running pair.</summary>
    void DiscardCandidate(ProfileItem preNode);

    /// <summary>True when the application works only in TUN mode.</summary>
    bool IsTunOnlyMode { get; }

    /// <summary>True when the process can create a TUN device (admin/root/sudo).</summary>
    bool CanStartTun { get; }

    /// <summary>True when the OS-level egress guard (hard kill switch) is armed.</summary>
    bool IsHardKillSwitchArmed { get; }

    /// <summary>Human-readable state of the OS egress guard, already sanitized.</summary>
    string? EgressGuardStatus { get; }

    /// <summary>
    /// True when a managed Mihomo+TUN pair is running and its TUN settings
    /// match the candidate context, so the profile can be switched by
    /// restarting Xray only and hot-reloading Mihomo in place.
    /// </summary>
    bool IsRunningTunCompatible(CoreConfigContext? preContext);

    /// <summary>
    /// Shows a blocking error dialog to the user (critical start/rollback failures).
    /// </summary>
    Task ShowErrorAsync(string message);

    /// <summary>
    /// Tries to apply changed rules / routing mode to the running Mihomo
    /// instance without restarting the cores or recreating the TUN adapter.
    /// Returns failure when no managed plan is running or TUN settings changed;
    /// callers then fall back to a full core reload.
    /// </summary>
    Task<RetResult> TryHotReloadConfigAsync();

    /// <summary>Disarms the OS egress guard immediately (button / app exit).</summary>
    Task<RetResult> DisarmHardKillSwitchAsync();

    /// <summary>
    /// Arms the hard egress guard for the duration of a planned pair/TUN
    /// transition (full reload), so the gap between stopping the old pair and
    /// starting the new one cannot send traffic directly. Returns success
    /// without arming when the guard is disabled (soft mode). On a successful
    /// start OnCoreStartedAsync clears the guard; on failure it is kept.
    /// </summary>
    Task<RetResult> ArmTransitionGuardAsync();

    /// <summary>Removes rules left by a previous crashed run; call once at startup.</summary>
    Task RecoverEgressGuardAsync();

    /// <summary>Called when the application is really exiting.</summary>
    Task OnAppClosingAsync();

    /// <summary>Version shown in the UI, for example 8.0.4-01.</summary>
    string DisplayVersion { get; }

    /// <summary>Version used by the updater, for example 8.0.4.1.</summary>
    string UpdateVersion { get; }
}
