namespace ServiceLib.V2FlashL;

/// <summary>
/// Static registry for the v2FlashL implementation. UI projects register the
/// real host at startup; tests and headless hosts keep the no-op default.
/// </summary>
public static class V2FlashLHost
{
    private static IV2FlashLHost _current = new NoopHost();

    public static IV2FlashLHost Current
    {
        get => _current;
        set => _current = value ?? new NoopHost();
    }

    public static void Reset() => _current = new NoopHost();

    private sealed class NoopHost : IV2FlashLHost
    {
        public bool IsEnabled => false;
        public bool KillSwitchEnabled => false;
        public string? ClashControllerSecret => null;
        public int? ClashControllerPort => null;
        public bool IsTunOnlyMode => false;
        public bool CanStartTun => false;
        public bool IsHardKillSwitchArmed => false;
        public string? EgressGuardStatus => null;
        public string DisplayVersion => Utils.GetVersionInfo();
        public string UpdateVersion => Utils.GetVersionInfoFull();

        public Task OnCoreStartedAsync(CoreConfigContext? managedPreContext) => Task.CompletedTask;
        public Task OnCoreStoppedAsync() => Task.CompletedTask;
        public Task OnCoreFailedAsync(string reason) => Task.CompletedTask;
        public Task<RetResult> DisarmHardKillSwitchAsync() => Task.FromResult(new RetResult(true, "no host", null));
        public Task RecoverEgressGuardAsync() => Task.CompletedTask;
        public Task OnAppClosingAsync() => Task.CompletedTask;
        public Task SetKillSwitchAsync(bool enabled) => Task.CompletedTask;
        public Task<RetResult> ExportDiagnosticLogAsync()
            => Task.FromResult(new RetResult(false, "v2FlashL host is not registered.", null));

        public bool IsV2FlashL(ProfileItem node) => false;

        public Task<SubscriptionMode?> AskSubscriptionModeAsync(IReadOnlyList<string> urls)
            => Task.FromResult<SubscriptionMode?>(null);

        public ProfileItem? CreateTunPreCore(ProfileItem node, Config config) => null;

        public RetResult GenerateAdaptedXrayConfig(ProfileItem node, string fileName)
            => new(false, "v2FlashL host is not registered.", null);

        public RetResult GenerateMihomoConfig(CoreConfigContext preContext, string fileName)
            => new(false, "v2FlashL host is not registered.", null);

        public string? BuildPreviewMihomoConfig(string? userRulesText) => null;
    }
}
