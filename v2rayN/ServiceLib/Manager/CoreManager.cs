[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("V2Flux.Tests")]

namespace ServiceLib.Manager;

/// <summary>
/// Core process processing class
/// </summary>
public class CoreManager
{
    private static readonly Lazy<CoreManager> _instance = new(() => new());
    public static CoreManager Instance => _instance.Value;
    private Config _config;

    [SupportedOSPlatform("windows")]
    private WindowsJobService? _processJob;

    private ProcessService? _processService;
    private ProcessService? _processPreService;
    private bool _linuxSudo = false;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _requestGate = new();
    private long _generation;
    private CancellationTokenSource? _pendingLoad;
    private bool _shuttingDown;
    private DateTime _startedAtUtc;
    private bool _runningPairUsesTun;
    private bool _managedTunObserved;
    private Timer? _tunWatchdog;
    private long _tunWatchdogGeneration;
    private int _tunWatchdogMisses;
    private const int TunWatchdogIntervalMs = 2000;
    private const int TunWatchdogMissLimit = 5;
    private Func<bool, string, Task>? _updateFunc;
    private volatile bool _lastLoadHotSwitchFailed;
    private const string _tag = "CoreHandler";

    /// <summary>True when the last LoadCore attempt failed in the hot-switch path.</summary>
    public bool LastLoadHotSwitchFailed => _lastLoadHotSwitchFailed;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _validatedConfigs = new();

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        _config = config;
        _updateFunc = updateFunc;

        //Copy the bin folder to the storage location (for init)
        if (Environment.GetEnvironmentVariable(Global.LocalAppData) == "1")
        {
            var fromPath = Utils.GetBaseDirectory("bin");
            var toPath = Utils.GetBinPath("");
            if (fromPath != toPath)
            {
                FileUtils.CopyDirectory(fromPath, toPath, true, false);
            }
        }

        if (Utils.IsNonWindows())
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo();
            foreach (var it in coreInfo)
            {
                if (it.CoreType == ECoreType.v2rayN)
                {
                    if (Utils.UpgradeAppExists(out var upgradeFileName))
                    {
                        await Utils.SetLinuxChmod(upgradeFileName);
                    }
                    continue;
                }

                foreach (var name in it.CoreExes)
                {
                    var exe = Utils.GetBinPath(Utils.GetExeName(name), it.CoreType.ToString());
                    if (File.Exists(exe))
                    {
                        await Utils.SetLinuxChmod(exe);
                    }
                }
            }
        }
    }

    public bool IsManagedCoreRunning { get; private set; }

    /// <summary>True only when a managed pair is running and its TUN adapter is actually up.</summary>
    public bool IsTunInterfacePresent
        => _runningPairUsesTun && ServiceLib.Common.TunInterfaceProbe.IsUp(ServiceLib.V2Flux.V2FluxConstants.TunDeviceName);

    /// <summary>Invalidates queued and in-flight loads without stopping the current pair.</summary>
    public void CancelPendingLoad()
    {
        lock (_requestGate) InvalidateLoad();
    }

    /// <summary>Prevents any further loads while the application is exiting.</summary>
    public void BeginShutdown()
    {
        lock (_requestGate)
        {
            _shuttingDown = true;
            InvalidateLoad();
        }
    }

    private long InvalidateLoad()
    {
        var generation = Interlocked.Increment(ref _generation);
        _pendingLoad?.Cancel();
        return generation;
    }

    /// <param name="mainContext">Resolved main context (with pre-socks ports already merged if applicable).</param>
    /// <param name="preContext">Optional pre-socks context passed to <see cref="CoreStartPreService"/>.</param>
    /// <param name="allowHotSwitch">False forces a full reload (used as a fallback after a failed hot-switch).</param>
    /// <param name="showHotSwitchError">False suppresses the modal error when the caller will retry with a full reload.</param>
    public async Task<bool> LoadCore(CoreConfigContext? mainContext, CoreConfigContext? preContext,
        bool allowHotSwitch = true, bool showHotSwitchError = true)
    {
        _lastLoadHotSwitchFailed = false;
        CancellationTokenSource load;
        long generation;
        Task turn;
        lock (_requestGate)
        {
            if (_shuttingDown) return false;
            generation = InvalidateLoad();
            _pendingLoad = load = new CancellationTokenSource();
            turn = _lifecycleGate.WaitAsync();
        }

        await turn;
        // Every start begins a new observation window: the watchdog must not
        // treat an adapter seen in a previous run as already present.
        _managedTunObserved = false;
        Interlocked.Exchange(ref _tunWatchdogMisses, 0);
        var token = load.Token;
        var managed = mainContext?.Node.PreSocksPort == V2FluxConstants.PreSocksSentinel;
        var usesTun = mainContext?.IsTunEnabled == true || preContext?.IsTunEnabled == true;
        var startupWatch = System.Diagnostics.Stopwatch.StartNew();
        var stoppedOldPair = false;
        var restoredOldPair = false;
        var started = false;
        string? candidateMain = null;
        string? candidatePre = null;
        ConfigRollback? mainRollback = null;
        ConfigRollback? preRollback = null;
        try
        {
            CheckLoad();
            if (mainContext == null)
            {
                await UpdateFunc(true, "Не удалось построить конфигурацию. Проверьте активный профиль и настройки TUN.");
                return false;
            }

            var node = mainContext.Node;
            var mainCoreType = mainContext.RunCoreType;
            var preCoreType = preContext?.RunCoreType;
            if (managed && (!V2FluxHost.Current.IsEnabled || !V2FluxHost.Current.CanStartTun ||
                            preContext is not { IsTunEnabled: true, RunCoreType: ECoreType.mihomo }))
            {
                await UpdateFunc(true, "A managed v2Flux profile requires the v2Flux TUN host and a Mihomo pre-core.");
                return false;
            }

            // Validate separate candidate files before stopping the old pair or
            // replacing its on-disk configs. Bad rule saves leave it alone.
            var mainFile = Utils.GetBinConfigPath(Global.CoreConfigFileName);
            candidateMain = CandidatePath(mainFile);
            var result = await CoreConfigHandler.GenerateClientConfig(mainContext, candidateMain);
            CheckLoad();
            if (!result.Success)
            {
                await UpdateFunc(true, result.Msg ?? ResUI.FailedGenDefaultConfiguration);
                return false;
            }
            var preFile = Utils.GetBinConfigPath(Global.CorePreConfigFileName);
            if (preContext is not null)
            {
                candidatePre = CandidatePath(preFile);
                var preResult = await CoreConfigHandler.GenerateClientConfig(preContext, candidatePre);
                CheckLoad();
                if (!preResult.Success)
                {
                    await UpdateFunc(true, preResult.Msg ?? ResUI.FailedGenDefaultConfiguration);
                    return false;
                }
            }
            var generatedMs = startupWatch.ElapsedMilliseconds;

            // Require both launch binaries, even for cores without a syntax test.
            // Xray and Mihomo syntax tests can run in parallel and use the cache.
            var validateMain = ValidateConfigAsync(mainCoreType, candidateMain, CoreInfoManager.Instance.GetCoreInfo(mainCoreType), token);
            var validatePre = preCoreType is { } type
                ? ValidateConfigAsync(type, candidatePre!, CoreInfoManager.Instance.GetCoreInfo(type), token)
                : Task.FromResult<(bool Success, string? Message)>((true, null));
            var validations = await Task.WhenAll(validateMain, validatePre);
            CheckLoad();
            foreach (var validation in validations)
            {
                if (validation.Success) continue;
                await UpdateFunc(true, validation.Message ?? ResUI.FailedGenDefaultConfiguration);
                return false;
            }
            Logging.SaveLog($"{_tag}: startup generate {generatedMs} ms, validate {startupWatch.ElapsedMilliseconds - generatedMs} ms");

            // A queued/duplicate Reload for the same profile, routing, mode, TUN
            // and user rules must not restart Xray or hot-switch Mihomo. Compare
            // the semantic hash captured at generation time with the running plan.
            var canHotSwitch = allowHotSwitch && managed && usesTun
                && preContext is { IsTunEnabled: true, RunCoreType: ECoreType.mihomo }
                && IsManagedCoreRunning && _runningPairUsesTun
                && _processService is { HasExited: false }
                && _processPreService is { HasExited: false }
                && V2FluxHost.Current.IsRunningTunCompatible(preContext);
            if (canHotSwitch && preContext is not null && V2FluxHost.Current.IsCandidateRedundant(preContext.Node))
            {
                Logging.SaveLog($"{_tag}: reload skipped: running pair already matches the requested configuration");
                V2FluxHost.Current.DiscardCandidate(preContext.Node);
                DeleteTemporaryConfig(candidateMain, "candidate");
                DeleteTemporaryConfig(candidatePre, "candidate");
                return true;
            }

            // Snapshot every file we will replace. A backup failure must not
            // disarm protection or stop the old working pair either.
            mainRollback = new ConfigRollback(mainFile);
            if (candidatePre is not null) preRollback = new ConfigRollback(preFile);
            CheckLoad();

            CheckLoad();
            // Do NOT disarm the egress guard before the candidate is known to
            // be running: a rejected/failed reload must keep an already armed
            // guard (fail-closed model C). The guard is cleared by
            // OnCoreStartedAsync only after a successful start.
            // Profile switch without touching TUN: keep Mihomo (and its TUN
            // adapter) alive, restart only Xray and hot-reload Mihomo with the
            // prepared config once the new bridge is ready. Full reload is used
            // when TUN settings changed or the pair is not a managed TUN pair.
            var hotSwitch = canHotSwitch;
            if (hotSwitch && preContext is not null && !IsPortFree(preContext.Node.Port))
            {
                var busyMessage = $"Порт локального SOCKS-моста {preContext.Node.Port} занят другим процессом. Прежний профиль оставлен работать; освободите порт и повторите.";
                Logging.SaveLog($"{_tag}: hot-switch aborted: bridge port {preContext.Node.Port} is busy");
                await UpdateFunc(true, busyMessage);
                try { await V2FluxHost.Current.ShowErrorAsync(busyMessage); } catch (Exception ex) { Logging.SaveLog(_tag, ex); }
                return false;
            }
            if (hotSwitch)
            {
                stoppedOldPair = true;
                var oldBridgePort = V2FluxHost.Current.RunningBridgePort ?? 0;
                // Prefer the exact config currently loaded in Mihomo: after a rules
                // hot-reload the on-disk configPre.json is stale, and rollback must
                // restore the hot-reloaded rules, not the older file.
                string? oldPreYaml = V2FluxHost.Current.GetRunningMihomoYaml();
                if (string.IsNullOrWhiteSpace(oldPreYaml))
                {
                    try
                    {
                        oldPreYaml = await File.ReadAllTextAsync(preFile, token);
                    }
                    catch (Exception ex)
                    {
                        Logging.SaveLog($"{_tag}: could not read previous Mihomo config for rollback: {ex.GetType().Name}");
                    }
                }
                _managedTunObserved = true;
                StartTunWatchdog(generation);
                Logging.SaveLog($"{_tag}: profile hot-switch: restarting Xray only, keeping Mihomo/TUN");
                var oldMain = _processService!;
                _processService = null;
                oldMain.Exited -= OnCoreExited;
                await StopProcessAsync(oldMain);
                CheckLoad();
                mainRollback.InstallCandidate(candidateMain);
                preRollback!.InstallCandidate(candidatePre);
                await UpdateFunc(false, node.GetSummary());
                await UpdateFunc(false, Utils.GetRuntimeInfo());
                await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
                CheckLoad();

                var (applyError, preReloaded) = await TryApplyHotSwitchAsync(mainContext, preContext!, preFile, token);
                if (applyError is null)
                {
                    Logging.SaveLog($"{_tag}: hot-switch applied at {startupWatch.ElapsedMilliseconds} ms");
                }
                else
                {
                    Logging.SaveLog($"{_tag}: hot-switch failed: {applyError}; restoring previous pair");
                    _lastLoadHotSwitchFailed = true;
                    var restored = await RestorePreviousPairAsync(mainContext, preContext, mainRollback, preRollback,
                        oldBridgePort, oldPreYaml, preReloaded, generation, token);
                    var message = restored
                        ? $"Не удалось применить новый профиль: {applyError}. Возвращён прежний рабочий профиль."
                        : $"Не удалось применить новый профиль: {applyError}. Прежний профиль восстановить не удалось; VPN остановлен.";
                    Logging.SaveLog($"{_tag}: {(restored ? "previous pair restored" : "previous pair restore failed")}");
                    if (showHotSwitchError)
                    {
                        await UpdateFunc(true, message);
                        try
                        {
                            await V2FluxHost.Current.ShowErrorAsync(message);
                        }
                        catch (Exception ex)
                        {
                            Logging.SaveLog(_tag, ex);
                        }
                    }
                    if (restored)
                    {
                        restoredOldPair = true;
                    }
                    return false;
                }
            }
            else
            {
                // A full reload tears the TUN down and recreates it. With hard
                // KS enabled, arm the OS guard before stopping the old pair so
                // the gap between StopPair and the new TUN cannot leak traffic
                // directly (fail-closed transition). Soft mode has no guard and
                // keeps the previous behavior; profile (Xray-config) switches
                // on a compatible TUN use the hot-switch branch above and do
                // not tear TUN down.
                var transitionTun = IsManagedCoreRunning && _runningPairUsesTun && usesTun && !TunWasDisabled();
                Logging.SaveLog($"{_tag}: full reload (managed={managed}, usesTun={usesTun}, transitionTun={transitionTun})");
                if (transitionTun)
                {
                    var transitionGuard = await V2FluxHost.Current.ArmTransitionGuardAsync();
                    if (!transitionGuard.Success)
                    {
                        var guardMessage = $"Не удалось взвести Hard Kill Switch на время переключения TUN: {transitionGuard.Msg ?? "неизвестная ошибка"}. Прежний профиль оставлен работать, переключение отменено.";
                        Logging.SaveLog($"{_tag}: transition aborted: {transitionGuard.Msg}");
                        await UpdateFunc(true, guardMessage);
                        try { await V2FluxHost.Current.ShowErrorAsync(guardMessage); } catch (Exception ex) { Logging.SaveLog(_tag, ex); }
                        return false;
                    }
                }
                stoppedOldPair = true;
                await StopPairAsync();
                CheckLoad();
                // Remove leftover core processes from this installation and
                // make sure the candidate bridge/controller ports are really
                // free before installing or starting anything new.
                await CleanupOrphanedCoresAsync(includeMihomo: true);
                if (!await EnsureStartPortsFreeAsync(preContext, managed, token))
                {
                    var busyMessage = "Порты для запуска ядер заняты другим процессом. VPN не запущен; освободите порты (или завершите остаточный процесс) и повторите.";
                    await UpdateFunc(true, busyMessage);
                    try { await V2FluxHost.Current.ShowErrorAsync(busyMessage); } catch (Exception ex) { Logging.SaveLog(_tag, ex); }
                    return false;
                }
                CheckLoad();
                mainRollback.InstallCandidate(candidateMain);
                if (candidatePre is not null) preRollback!.InstallCandidate(candidatePre);

            await UpdateFunc(false, node.GetSummary());
            await UpdateFunc(false, Utils.GetRuntimeInfo());
            await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
            await Task.Delay(100, token);
            if (Utils.IsWindows() && usesTun)
            {
                await Task.Delay(100, token);
                await WindowsUtils.RemoveTunDevice();
            }

            CheckLoad();
            // On Windows both cores start in parallel: Mihomo creates TUN right
            // away instead of waiting for Xray's bridge port, and the bridge
            // check runs after both launches. On Unix TUN cores may need sudo,
            // so keep the sequential order there.
            var parallelStart = Utils.IsWindows() && preContext is not null;
            if (parallelStart)
            {
                var parallelWatch = System.Diagnostics.Stopwatch.StartNew();
                var starts = await Task.WhenAll(CoreStart(mainContext, token), CoreStartPreService(preContext, token));
                CheckLoad();
                Logging.SaveLog($"{_tag}: parallel core start {parallelWatch.ElapsedMilliseconds} ms (main={starts[0]}, pre={starts[1]})");
                if (!starts[0] || !starts[1]) return false;
            }
            else
            {
                if (!await CoreStart(mainContext, token)) return false;
            }
            CheckLoad();
            var bridgeReady = await WaitForProxyPort(preContext, managed, token);
            CheckLoad();
            if (managed && !bridgeReady)
            {
                await UpdateFunc(true, ResUI.FailedToRunCore);
                return false;
            }
            if (!parallelStart && !await CoreStartPreService(preContext, token)) return false;
            CheckLoad();
            Logging.SaveLog($"{_tag}: cores started and bridge ready at {startupWatch.ElapsedMilliseconds} ms");

            if (_processService is not { HasExited: false } || (preContext is not null && _processPreService is not { HasExited: false }))
            {
                await UpdateFunc(true, ResUI.FailedToRunCore);
                return false;
            }
            }

            // Fail-closed model C: a managed start is successful only after
            // the TUN adapter is actually visible. The wait returns as soon as
            // the adapter appears (normally ~1 s after parallel start); a real
            // absence fails the start, stops the partial pair and shows an error.
            if (managed && usesTun)
            {
                var tunWatch = System.Diagnostics.Stopwatch.StartNew();
                var tunReady = await WaitForManagedTunAsync(token);
                CheckLoad();
                if (!tunReady)
                {
                    var preExited = _processPreService is { HasExited: true };
                    var mainExited = _processService is { HasExited: true };
                    Logging.SaveLog($"{_tag}: managed TUN not confirmed (preExited={preExited}, mainExited={mainExited}, elapsed={tunWatch.ElapsedMilliseconds} ms); {TunInterfaceProbe.GetDiagnostics(V2FluxConstants.TunDeviceName)}");
                    var exitedCore = preExited ? _processPreService : mainExited ? _processService : null;
                    if (exitedCore is not null)
                    {
                        Logging.SaveLog($"{_tag}: core exited while waiting for TUN (pid={exitedCore.Id}, exitCode={exitedCore.ExitCode?.ToString() ?? "unknown"}); recent output:\n{exitedCore.GetRecentOutput()}");
                    }
                    var tunMessage = preExited
                        ? "Mihomo завершился при создании TUN. VPN не запущен; проверьте лог приложения (Wintun, конфликт TUN, конфигурация) и права администратора/root."
                        : mainExited
                            ? "Xray завершился во время запуска TUN. VPN не запущен; проверьте лог приложения и выбранный профиль."
                            : "TUN-интерфейс не появился за отведённое время. VPN не запущен; проверьте права администратора/root, Wintun и порты. Диагностика записана в лог.";
                    await UpdateFunc(true, tunMessage);
                    try
                    {
                        await V2FluxHost.Current.ShowErrorAsync(tunMessage);
                    }
                    catch (Exception ex)
                    {
                        Logging.SaveLog(_tag, ex);
                    }
                    return false;
                }
                _managedTunObserved = true;
                Logging.SaveLog($"{_tag}: managed TUN adapter ready at {startupWatch.ElapsedMilliseconds} ms (probe {tunWatch.ElapsedMilliseconds} ms)");
            }

            await V2FluxHost.Current.OnCoreStartedAsync(managed ? preContext : null);
            await UpdateFunc(true, node.GetSummary());
            Logging.SaveLog($"{_tag}: startup total {startupWatch.ElapsedMilliseconds} ms");
            lock (_requestGate)
            {
                CheckLoad();
                AppManager.Instance.RunningCoreType = preCoreType ?? mainCoreType;
                IsManagedCoreRunning = managed;
                _runningPairUsesTun = usesTun;
                _startedAtUtc = DateTime.UtcNow;
                SubscribeExits();
                if (managed && usesTun)
                {
                    StartTunWatchdog(generation);
                }
                started = true;
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || TunWasDisabled())
        {
            return false;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"CoreLoadFailed: {ex.GetType().Name}");
            await UpdateFunc(true, ResUI.FailedToRunCore);
            return false;
        }
        finally
        {
            try
            {
                if (!started && stoppedOldPair && !restoredOldPair)
                {
                    // Clean up any partial pair before another lifecycle operation enters.
                    await StopPairAsync();
                    if (TunWasDisabled())
                    {
                        // TUN OFF is an explicit direct-access action: a guard
                        // armed for a transition must not keep the network
                        // blocked after the user turned VPN off.
                        try { await V2FluxHost.Current.DisarmHardKillSwitchAsync(); } catch (Exception ex) { Logging.SaveLog(_tag, ex); }
                    }
                    else if (!token.IsCancellationRequested)
                        await V2FluxHost.Current.OnCoreFailedAsync("start-failed");
                }
                else
                {
                    // A rejected reload leaves the previous pair running. Its
                    // watchdog was tied to the invalidated generation, so arm a
                    // new observation window for the still-running pair instead
                    // of silently losing TUN-loss detection.
                    if (!started && !stoppedOldPair && !restoredOldPair
                        && IsCurrentGeneration(generation)
                        && IsManagedCoreRunning && _runningPairUsesTun
                        && !TunWasDisabled() && !token.IsCancellationRequested
                        && _processService is { HasExited: false }
                        && _processPreService is { HasExited: false })
                    {
                        _managedTunObserved = true;
                        Interlocked.Exchange(ref _tunWatchdogMisses, 0);
                        StartTunWatchdog(generation);
                        Logging.SaveLog($"{_tag}: reload rejected; TUN watchdog re-armed for the running pair");
                    }
                    if (IsCurrentGeneration(generation))
                    {
                        // Catch an exit during subscription or during a rejected reload.
                        var exited = _processPreService is { HasExited: true } ? _processPreService
                            : _processService is { HasExited: true } ? _processService : null;
                        if (exited is not null) _ = HandleUnexpectedExitAsync(exited, generation);
                    }
                }
            }
            finally
            {
                // Keep a backup only if restoring it failed, for manual recovery.
                preRollback?.Finish(started);
                mainRollback?.Finish(started);
                DeleteTemporaryConfig(candidateMain, "candidate");
                DeleteTemporaryConfig(candidatePre, "candidate");
                lock (_requestGate)
                {
                    if (ReferenceEquals(_pendingLoad, load)) _pendingLoad = null;
                    load.Dispose();
                }
                _lifecycleGate.Release();
            }
        }

        // The live switch also covers TUN OFF while the UI was still building
        // the context (before it could register a generation with LoadCore).
        bool TunWasDisabled() => usesTun && _config?.TunModeItem?.EnableTun == false;
        void CheckLoad()
        {
            token.ThrowIfCancellationRequested();
            if (TunWasDisabled()) throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// Watches the managed TUN adapter while the pair is running. Process
    /// liveness alone does not prove the tunnel still exists: a deleted or
    /// broken adapter with live processes would leak traffic outside the
    /// tunnel. A short grace period avoids reacting to a transient reset.
    /// </summary>
    private static readonly TimeSpan TunReadyTimeout = TimeSpan.FromSeconds(15);
    private const int TunReadyPollMs = 100;

    /// <summary>
    /// Waits until the managed TUN adapter really exists. A successful core
    /// start without a TUN interface is not a working VPN (fail-closed model C):
    /// startup fails, the partial pair is stopped and the user gets an error.
    /// The probe bypasses the short cache so a just-created adapter is seen
    /// immediately and the happy path does not wait for the full timeout.
    /// </summary>
    private async Task<bool> WaitForManagedTunAsync(CancellationToken token)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TunReadyTimeout)
        {
            token.ThrowIfCancellationRequested();
            if (TunInterfaceProbe.IsUp(V2FluxConstants.TunDeviceName, fresh: true))
            {
                return true;
            }
            // A core that already died (for example Mihomo failed to create
            // the Wintun adapter) will never make TUN appear. Fail immediately
            // and let the caller report the real reason instead of waiting the
            // full timeout and blaming the probe.
            if (_processPreService is { HasExited: true } || _processService is { HasExited: true })
            {
                return false;
            }
            await Task.Delay(TunReadyPollMs, token);
        }
        return TunInterfaceProbe.IsUp(V2FluxConstants.TunDeviceName, fresh: true);
    }

    private void StartTunWatchdog(long generation)
    {
        StopTunWatchdog();
        _managedTunObserved = true;
        _tunWatchdogGeneration = generation;
        _tunWatchdogMisses = 0;
        _tunWatchdog = new Timer(_ => OnTunWatchdogTick(), null, TunWatchdogIntervalMs, TunWatchdogIntervalMs);
    }

    private void StopTunWatchdog()
    {
        var timer = Interlocked.Exchange(ref _tunWatchdog, null);
        timer?.Dispose();
    }

    private void OnTunWatchdogTick()
    {
        try
        {
            var generation = _tunWatchdogGeneration;
            if (Volatile.Read(ref _shuttingDown)
                || !IsCurrentGeneration(generation)
                || !IsManagedCoreRunning
                || !_runningPairUsesTun
                || _config?.TunModeItem?.EnableTun == false)
            {
                return;
            }
            // TUN creation and route setup take a moment on every start; a
            // probe miss during this window is not a failure. After it, a
            // missing adapter is a confirmed loss: stop the pair and let the
            // host arm the hard guard (fail-closed, model C).
            if (DateTime.UtcNow - _startedAtUtc < TimeSpan.FromSeconds(10))
            {
                return;
            }
            var tunUp = TunInterfaceProbe.IsUp(V2FluxConstants.TunDeviceName, fresh: true);
            if (tunUp)
            {
                Interlocked.Exchange(ref _tunWatchdogMisses, 0);
                return;
            }
            if (Interlocked.Increment(ref _tunWatchdogMisses) < TunWatchdogMissLimit)
            {
                return;
            }
            Interlocked.Exchange(ref _tunWatchdogMisses, 0);
            _ = HandleTunLostAsync(generation);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }

    private async Task HandleTunLostAsync(long generation)
    {
        if (!IsCurrentGeneration(generation))
        {
            return;
        }
        await _lifecycleGate.WaitAsync();
        try
        {
            if (Volatile.Read(ref _shuttingDown)
                || !IsCurrentGeneration(generation)
                || !IsManagedCoreRunning
                || !_runningPairUsesTun
                || _config?.TunModeItem?.EnableTun == false)
            {
                return;
            }
            // Second confirmation after a short delay: a single transient probe
            // miss must not arm a hard guard and block a healthy tunnel. Only a
            // TUN that is still missing after the grace window counts as lost.
            await Task.Delay(2000);
            if (Volatile.Read(ref _shuttingDown)
                || !IsCurrentGeneration(generation)
                || !IsManagedCoreRunning
                || !_runningPairUsesTun
                || _config?.TunModeItem?.EnableTun == false)
            {
                return;
            }
            if (TunInterfaceProbe.IsUp(V2FluxConstants.TunDeviceName, fresh: true))
            {
                Logging.SaveLog($"{_tag}: managed TUN adapter probe miss was transient; loss cancelled");
                Interlocked.Exchange(ref _tunWatchdogMisses, 0);
                return;
            }
            StopTunWatchdog();
            var uptime = DateTime.UtcNow - _startedAtUtc;
            Logging.SaveLog($"{_tag}: managed TUN adapter disappeared after {uptime.TotalSeconds:F1}s while the cores were alive (confirmed); stopping the pair and arming the guard (if enabled)");
            var hardGuardEnabled = _config?.V2FluxItem is { KillSwitchEnabled: true, KillSwitchHard: true };
            // Do not promise egress blocking before the arm attempt succeeds: the
            // host reports the actual guard state separately.
            await UpdateFunc(true, hardGuardEnabled
                ? "TUN-интерфейс пропал при живых ядрах. Подключение остановлено; проверьте статус Hard Kill Switch и запустите профиль снова."
                : "TUN-интерфейс пропал при живых ядрах. Подключение остановлено; прямой выход в сеть не блокируется. Проверьте подключение и запустите профиль снова.");
            // "tun-lost" is an arm-worthy failure for the hard guard (when the
            // user enabled it); it is not a transient warning anymore.
            await V2FluxHost.Current.OnCoreFailedAsync("tun-lost");
            await StopPairAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private static string CandidatePath(string target)
        => Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)}.candidate-{Guid.NewGuid():N}{Path.GetExtension(target)}");

    internal sealed class ConfigRollback
    {
        private readonly string _target;
        private string? _backup;
        private bool _targetChanged;

        internal ConfigRollback(string target)
        {
            _target = target;
            try
            {
                // Unlike File.Exists, this does not treat an access error as a missing file.
                File.GetAttributes(target);
            }
            catch (FileNotFoundException)
            {
                return;
            }

            var backup = $"{target}.{Guid.NewGuid():N}.v2fl-rollback";
            try
            {
                File.Copy(target, backup);
                Utils.RestrictSensitiveFile(backup);
                _backup = backup;
            }
            catch
            {
                DeleteTemporaryConfig(backup, "rollback");
                throw;
            }
        }

        internal void InstallCandidate(string candidate)
        {
            _targetChanged |= ClearReadOnly(_target);
            File.Move(candidate, _target, overwrite: true);
            Utils.RestrictSensitiveFile(_target);
            _targetChanged = true;
        }

        /// <summary>
        /// Restores the backup over the target immediately (used when a
        /// hot-switch fails and the previous pair must be started again).
        /// Returns false if the target was changed but no backup exists.
        /// </summary>
        internal bool Restore()
        {
            if (!_targetChanged) return true;
            if (_backup is null || !File.Exists(_backup)) return false;
            try
            {
                ClearReadOnly(_target);
                File.Move(_backup, _target, overwrite: true);
                Utils.RestrictSensitiveFile(_target);
                _backup = null;
                _targetChanged = false;
                return true;
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{_tag}: could not restore {Path.GetFileName(_target)}: {ex.GetType().Name}");
                return false;
            }
        }

        internal void Finish(bool started)
        {
            if (started || !_targetChanged)
            {
                DeleteTemporaryConfig(_backup, "rollback");
                return;
            }

            try
            {
                ClearReadOnly(_target);
                if (_backup is null) File.Delete(_target);
                else File.Move(_backup, _target, overwrite: true);
                Utils.RestrictSensitiveFile(_target);
                Logging.SaveLog($"{_tag}: rolled back {Path.GetFileName(_target)} after failed startup");
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{_tag}: could not roll back {Path.GetFileName(_target)}: {ex.GetType().Name}; backup: {_backup ?? "none"}");
            }
        }
    }

    private static bool ClearReadOnly(string path)
    {
        if (!File.Exists(path)) return false;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) == 0) return false;
        var writableAttributes = attributes & ~FileAttributes.ReadOnly;
        File.SetAttributes(path, writableAttributes == 0 ? FileAttributes.Normal : writableAttributes);
        return true;
    }

    private static void DeleteTemporaryConfig(string? path, string kind)
    {
        if (path is null) return;
        try
        {
            ClearReadOnly(path);
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: could not remove {kind} config: {ex.GetType().Name}");
        }
    }

    private static string BuildValidationKey(ECoreType coreType, string configFile, string exe)
    {
        try
        {
            var configHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(configFile)));
            var exeInfo = new FileInfo(exe);
            // Validation may load external geo assets; invalidate the cache when
            // they change even if the config and the core binary did not.
            var assetFingerprint = string.Concat(
                new[] { "geoip.dat", "geosite.dat", "geoip.db", "geosite.db" }
                    .Select(name =>
                    {
                        try
                        {
                            var path = Utils.GetBinPath(name);
                            if (!File.Exists(path)) return string.Empty;
                            var info = new FileInfo(path);
                            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks};";
                        }
                        catch
                        {
                            return string.Empty;
                        }
                    }));
            return $"{coreType}|{configHash}|{exeInfo.Length}|{exeInfo.LastWriteTimeUtc.Ticks}|{assetFingerprint}";
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static async Task<(bool Success, string? Message)> ValidateConfigAsync(
        ECoreType coreType, string configFile, CoreInfo? info, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var exe = info?.CoreExes is { Count: > 0 } ? CoreInfoManager.Instance.GetCoreExecFile(info, out _) : null;
            if (!File.Exists(exe))
            {
                Logging.SaveLog($"{_tag}: {coreType} binary not found; reload rejected");
                return (false, $"Не найден исполняемый файл {coreType}. Установите ядро и повторите загрузку (работающее подключение не остановлено).");
            }
            if (!File.Exists(configFile))
            {
                return (false, $"Файл конфигурации {coreType} не был создан (работающее подключение не остановлено).");
            }
            if (coreType is not (ECoreType.Xray or ECoreType.mihomo)) return (true, null);

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Utils.GetBinConfigPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var cacheKey = BuildValidationKey(coreType, configFile, exe);
            if (cacheKey.Length > 0 && _validatedConfigs.ContainsKey(cacheKey))
            {
                return (true, null);
            }

            var args = coreType == ECoreType.mihomo
                ? new[] { "-t", "-f", configFile, "-d", Utils.GetBinPath("") }
                : new[] { "run", "-test", "-c", configFile };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);
            foreach (var (key, value) in info!.Environment) startInfo.Environment[key] = value;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Validator did not start.");
            try
            {
                // Drain both streams without retaining or logging potentially sensitive config details.
                var output = Task.WhenAll(
                    process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token));
                // Cancellation must not wait on a pipe read until the child exits.
                await process.WaitForExitAsync(timeout.Token);
                await output.WaitAsync(timeout.Token);
                if (process.ExitCode == 0)
                {
                    if (cacheKey.Length > 0)
                    {
                        if (_validatedConfigs.Count > 64) _validatedConfigs.Clear();
                        _validatedConfigs.TryAdd(cacheKey, 0);
                    }
                    return (true, null);
                }
                Logging.SaveLog($"{_tag}: {coreType} config validation failed (exit {process.ExitCode}); output suppressed");
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
                catch (Exception ex)
                {
                    Logging.SaveLog($"{_tag}: could not stop {coreType} validator: {ex.GetType().Name}");
                }
                token.ThrowIfCancellationRequested();
                Logging.SaveLog($"{_tag}: {coreType} config validation timed out");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logging.SaveLog($"{_tag}: {coreType} config validation failed: {ex.GetType().Name}");
        }
        var guidance = coreType == ECoreType.mihomo
            ? "Проверьте пользовательские правила и обновите подписку"
            : "Проверьте профиль и настройки ядра";
        return (false, $"Конфигурация {coreType} не прошла проверку. {guidance} (работающее подключение не остановлено).");
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(List<ServerTestItem> selecteds)
    {
        var coreType = selecteds.FirstOrDefault()?.CoreType == ECoreType.sing_box ? ECoreType.sing_box : ECoreType.Xray;
        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, configPath, selecteds, coreType);
        await UpdateFunc(false, result.Msg);
        if (result.Success != true)
        {
            return null;
        }

        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await UpdateFunc(false, configPath);

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(ServerTestItem testItem)
    {
        var node = await ConfigDbQuery.GetProfileItem(testItem.IndexId);
        if (node is null)
        {
            return null;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var (context, _) = await CoreConfigContextBuilder.Build(_config, node);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, context, testItem, configPath);
        if (result.Success != true)
        {
            return null;
        }

        var coreType = context.RunCoreType;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task CoreStop()
    {
        Task turn;
        lock (_requestGate)
        {
            // Enqueue the stop before a later LoadCore can enqueue a new pair.
            turn = _lifecycleGate.WaitAsync();
            InvalidateLoad();
        }
        await turn;
        try
        {
            await StopPairAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    // Only the owner of the lifecycle gate may stop a pair. This internal
    // stop deliberately does not invalidate the generation being loaded.
    private async Task StopPairAsync()
    {
        StopTunWatchdog();
        var main = _processService;
        var pre = _processPreService;
        if (main is not null) main.Exited -= OnCoreExited;
        if (pre is not null) pre.Exited -= OnCoreExited;
        _processService = _processPreService = null;

        if (_linuxSudo)
        {
            _linuxSudo = false;
            try
            {
                await CoreAdminManager.Instance.KillProcessAsLinuxSudo();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
        }

        var ports = new[]
            {
                V2FluxHost.Current.RunningBridgePort,
                V2FluxHost.Current.RunningProtectPort,
                V2FluxHost.Current.ClashControllerPort,
            }
            .Where(p => p is > 0)
            .Select(p => p!.Value)
            .Distinct()
            .ToArray();
        // Stopping the two processes is independent; do it concurrently so a
        // slow exit does not add to every reload.
        var stopResults = await Task.WhenAll(StopProcessAsync(main), StopProcessAsync(pre));
        if (stopResults.Any(stopped => !stopped))
        {
            Logging.SaveLog($"{_tag}: one or more core processes could not be confirmed stopped");
        }
        if (ports.Length > 0 && !await Utils.WaitForPortsFreeAsync(ports, TimeSpan.FromSeconds(5)))
        {
            var busy = ports.Where(Utils.IsPortInUse).ToArray();
            Logging.SaveLog($"{_tag}: ports still busy after stopping the pair: {string.Join(",", busy)}");
        }
        IsManagedCoreRunning = false;
        _runningPairUsesTun = false;
        AppManager.Instance.RunningCoreType = default;
        await V2FluxHost.Current.OnCoreStoppedAsync();
    }

    private static async Task<bool> StopProcessAsync(ProcessService? process)
    {
        if (process is null) return true;
        try
        {
            using (process) return await process.StopAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return false;
        }
    }

    private void SubscribeExits()
    {
        if (_processService is not null) _processService.Exited += OnCoreExited;
        if (_processPreService is not null) _processPreService.Exited += OnCoreExited;
    }

    private bool IsCurrentGeneration(long generation) => Volatile.Read(ref _generation) == generation;

    private void OnCoreExited(ProcessService process)
        => _ = HandleUnexpectedExitAsync(process, Volatile.Read(ref _generation));

    private async Task HandleUnexpectedExitAsync(ProcessService process, long generation)
    {
        var exitedAt = DateTime.UtcNow;
        // Bound the debounce for a concurrent stop/reload; the direct route
        // can return as soon as the TUN core dies.
        await Task.Delay(100);
        if (Volatile.Read(ref _shuttingDown) || !IsCurrentGeneration(generation)) return;

        await _lifecycleGate.WaitAsync();
        var shouldStop = false;
        try
        {
            if (!IsCurrentExit()) return;
            shouldStop = true;
            var stableFor = exitedAt - _startedAtUtc;
            var role = ReferenceEquals(process, _processPreService) ? "pre-core" : "main-core";
            var unstable = stableFor < TimeSpan.FromSeconds(5);
            var exitCode = process.ExitCode;
            var recentOutput = process.GetRecentOutput();
            // The OS egress guard is a v2Flux feature: it must not block the
            // machine because an ordinary (non-managed) profile crashed.
            var managedTunPair = IsManagedCoreRunning && _runningPairUsesTun;
            // Arm (for stable crashes only) before awaiting any UI notification.
            // TUN OFF updates the setting before it can enqueue CoreStop.
            if (!IsCurrentExit() || TunIsBeingDisabled()) return;
            await V2FluxHost.Current.OnCoreFailedAsync(unstable
                ? "unstable-start"
                : managedTunPair ? "unexpected-core-exit" : "unexpected-core-exit-non-managed");
            if (!IsCurrentExit() || TunIsBeingDisabled()) return;
            if (unstable)
            {
                Logging.SaveLog($"{_tag}: {role} exited {stableFor.TotalSeconds:F1}s after start (pid={process.Id}, exitCode={exitCode?.ToString() ?? "unknown"}); unstable start; recent output:\n{recentOutput}");
                await UpdateFunc(true, "Ядро v2Flux не смогло стабильно запуститься. Проверьте правила и конфигурацию; блокировка сети не включается.");
            }
            else
            {
                Logging.SaveLog($"{_tag}: unexpected {role} exit after {stableFor.TotalSeconds:F0}s (pid={process.Id}, exitCode={exitCode?.ToString() ?? "unknown"}); stopping both cores (fail-closed); recent output:\n{recentOutput}");
                // Neutral user text: soft mode does not block direct egress; the
                // hard guard reports its own state after the arm attempt.
                await UpdateFunc(true, managedTunPair && _config?.V2FluxItem is { KillSwitchEnabled: true, KillSwitchHard: true }
                    ? "Ядро v2Flux остановилось неожиданно. Подключение остановлено; проверьте статус Hard Kill Switch."
                    : "Ядро v2Flux остановилось неожиданно. Подключение остановлено; прямой выход в сеть не блокируется, проверьте подключение и запустите профиль снова.");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        finally
        {
            try
            {
                if (shouldStop && IsCurrentExit()) await StopPairAsync();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        bool IsCurrentExit() => !Volatile.Read(ref _shuttingDown) && IsCurrentGeneration(generation) &&
            (ReferenceEquals(process, _processService) || ReferenceEquals(process, _processPreService));
        bool TunIsBeingDisabled() => _runningPairUsesTun && _config?.TunModeItem?.EnableTun == false;
    }

    #region Private

    private async Task<bool> CoreStart(CoreConfigContext context, CancellationToken token)
    {
        var node = context.Node;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(context.RunCoreType);

        var displayLog = node.ConfigType != EConfigType.Custom || node.DisplayLog;
        var proc = await RunProcess(coreInfo, Global.CoreConfigFileName, displayLog, true, context.IsTunEnabled, token);
        if (proc is null)
        {
            return false;
        }
        _processService = proc;
        return true;
    }

    private async Task<bool> CoreStartPreService(CoreConfigContext? preContext, CancellationToken token)
    {
        if (preContext is null)
        {
            return true;
        }

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(preContext.RunCoreType);
        var proc = await RunProcess(coreInfo, Global.CorePreConfigFileName, true, true, preContext.IsTunEnabled, token);
        if (proc is null)
        {
            return false;
        }

        _processPreService = proc;
        return true;
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }

    private static bool IsPortFree(int port)
    {
        if (port <= 0) return true;
        try
        {
            var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            tcp.Start();
            tcp.Stop();
        }
        catch
        {
            return false;
        }
        try
        {
            using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> WaitForPortsFreeAsync(IEnumerable<int> ports, TimeSpan timeout)
    {
        var list = ports.Where(p => p > 0).Distinct().ToArray();
        if (list.Length == 0) return true;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (list.All(IsPortFree)) return true;
            if (watch.Elapsed >= timeout) return false;
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Stops core processes that were left behind by a previous run/crash and
    /// still point to our bundled xray/mihomo binaries. Foreign processes are
    /// never killed: they only produce a clear "port is busy" error.
    /// </summary>
    private async Task CleanupOrphanedCoresAsync(bool includeMihomo)
    {
        try
        {
            var names = includeMihomo ? new[] { "xray", "mihomo" } : new[] { "xray" };
            var dirs = new List<string>();
            foreach (var name in names)
            {
                var coreType = name == "xray" ? ECoreType.Xray : ECoreType.mihomo;
                var exe = Utils.GetBinPath(Utils.GetExeName(name), coreType.ToString());
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir);
            }
            if (dirs.Count == 0) return;
            var ownIds = new HashSet<int> { Environment.ProcessId };
            if (_processService is { HasExited: false } p1) ownIds.Add(p1.Id);
            if (_processPreService is { HasExited: false } p2) ownIds.Add(p2.Id);
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (ownIds.Contains(process.Id)) continue;
                    var processName = process.ProcessName;
                    if (!names.Contains(processName, StringComparer.OrdinalIgnoreCase)) continue;
                    string? path = null;
                    try { path = process.MainModule?.FileName; } catch { }
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!dirs.Any(dir => path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                         || path.StartsWith(dir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    Logging.SaveLog($"{_tag}: killing orphaned {processName} process {process.Id}");
                    ownIds.Add(process.Id);
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(cts.Token);
                    }
                    catch (Exception ex)
                    {
                        Logging.SaveLog($"{_tag}: could not stop orphaned {processName} {process.Id}: {ex.GetType().Name}");
                    }
                }
                catch
                {
                    // Access denied for another user's process: ignore, the
                    // port preflight will report a clear error if it matters.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: orphan cleanup failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Verifies that the bridge/controller ports of the candidate are free.
    /// A busy port after stopping the old pair means an orphaned core or a
    /// foreign process: start is aborted with a clear error instead of letting
    /// the new core fail with a cryptic message or silently reuse a port.
    /// </summary>
    private async Task<bool> EnsureStartPortsFreeAsync(CoreConfigContext? preContext, bool managed, CancellationToken token)
    {
        var ports = new List<int>();
        if (preContext?.Node.Port is int bridge and > 0) ports.Add(bridge);
        if (managed)
        {
            ports.Add(V2FluxHost.Current.ClashControllerPort ?? AppManager.Instance.StatePort2);
        }
        if (ports.Count == 0) return true;
        if (await WaitForPortsFreeAsync(ports, TimeSpan.FromSeconds(5))) return true;
        var busy = ports.Where(p => !IsPortFree(p)).ToArray();
        Logging.SaveLog($"{_tag}: start aborted, ports still busy after stop: {string.Join(",", busy)}");
        return false;
    }

    /// <summary>
    /// Starts the candidate Xray, waits for its bridge and hot-reloads Mihomo.
    /// Returns an error text and whether Mihomo was already reloaded (needed to
    /// decide whether the previous Mihomo config must be restored on failure).
    /// </summary>
    private async Task<(string? Error, bool Reloaded)> TryApplyHotSwitchAsync(
        CoreConfigContext mainContext, CoreConfigContext preContext, string preFile, CancellationToken token)
    {
        try
        {
            if (!await CoreStart(mainContext, token))
            {
                return ("новое ядро Xray не запустилось", false);
            }
            token.ThrowIfCancellationRequested();
            var bridgeReady = await WaitForProxyPort(preContext, managed: true, token);
            token.ThrowIfCancellationRequested();
            if (!bridgeReady)
            {
                return ("Xray не открыл локальный SOCKS-мост", false);
            }
            if (_processPreService is not { HasExited: false })
            {
                return ("Mihomo остановился во время переключения", false);
            }
            // SubscribeExits() below re-subscribes both processes; drop the old
            // pre-core handler so a later exit is not reported twice.
            _processPreService.Exited -= OnCoreExited;
            string preparedYaml;
            try
            {
                preparedYaml = await File.ReadAllTextAsync(preFile, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logging.SaveLog($"{_tag}: could not read prepared Mihomo config: {ex.GetType().Name}");
                return ("не удалось прочитать подготовленный конфиг Mihomo", false);
            }
            var reload = await ClashApiManager.Instance.ReloadConfig(preparedYaml);
            token.ThrowIfCancellationRequested();
            if (!reload.Success)
            {
                Logging.SaveLog($"{_tag}: hot-switch Mihomo reload failed: {reload.Msg}");
                return (reload.Msg ?? "Mihomo отклонил новую конфигурацию", false);
            }
            return (null, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: hot-switch exception: {ex.GetType().Name}");
            return ("ошибка при переключении профиля", false);
        }
    }

    /// <summary>
    /// Rolls a failed hot-switch back to the previous working pair: restores
    /// the old config files (and Mihomo config if it was already reloaded),
    /// starts the old Xray again on the old bridge port and re-arms the TUN
    /// watchdog. Returns false when the old pair could not be restored.
    /// </summary>
    private async Task<bool> RestorePreviousPairAsync(
        CoreConfigContext mainContext, CoreConfigContext? preContext,
        ConfigRollback? mainRollback, ConfigRollback? preRollback,
        int oldBridgePort, string? oldPreYaml, bool preReloaded,
        long generation, CancellationToken token)
    {
        try
        {
            var candidateMain = _processService;
            if (candidateMain is not null)
            {
                _processService = null;
                candidateMain.Exited -= OnCoreExited;
                await StopProcessAsync(candidateMain);
            }
            if (mainRollback is null || !mainRollback.Restore())
            {
                Logging.SaveLog($"{_tag}: hot-switch rollback could not restore Xray config");
                return false;
            }
            if (preRollback is not null && !preRollback.Restore())
            {
                Logging.SaveLog($"{_tag}: hot-switch rollback could not restore Mihomo config file");
                return false;
            }
            // Always restore the old Mihomo runtime, even if the failed PUT's
            // response was lost (preReloaded=false): it is idempotent when the old
            // config is still loaded, and it prevents an unacknowledged new config
            // from remaining active while the UI claims the old pair was restored.
            if (oldPreYaml is null)
            {
                if (preReloaded)
                {
                    Logging.SaveLog($"{_tag}: hot-switch rollback has no previous Mihomo YAML to restore");
                    return false;
                }
            }
            else
            {
                var back = await ClashApiManager.Instance.ReloadConfig(oldPreYaml);
                if (!back.Success)
                {
                    Logging.SaveLog($"{_tag}: hot-switch rollback could not restore Mihomo runtime: {back.Msg}");
                    return false;
                }
            }
            if (_processPreService is not { HasExited: false })
            {
                Logging.SaveLog($"{_tag}: hot-switch rollback: Mihomo is not running");
                return false;
            }
            if (!await CoreStart(mainContext, token))
            {
                Logging.SaveLog($"{_tag}: hot-switch rollback: old Xray did not start");
                return false;
            }
            var ready = await WaitForProxyPort(preContext, managed: true, token,
                oldBridgePort > 0 ? oldBridgePort : null);
            if (!ready || _processPreService is not { HasExited: false })
            {
                Logging.SaveLog($"{_tag}: hot-switch rollback: old bridge port {oldBridgePort} is not ready");
                return false;
            }
            _processPreService.Exited -= OnCoreExited;
            lock (_requestGate)
            {
                IsManagedCoreRunning = true;
                _runningPairUsesTun = true;
            }
            SubscribeExits();
            _managedTunObserved = TunInterfaceProbe.IsUp(V2FluxConstants.TunDeviceName, fresh: true);
            StartTunWatchdog(generation);
            V2FluxHost.Current.OnHotSwitchRolledBack();
            return true;
        }
        catch (OperationCanceledException)
        {
            Logging.SaveLog($"{_tag}: hot-switch rollback cancelled");
            return false;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: hot-switch rollback failed: {ex.GetType().Name}");
            return false;
        }
    }

    private static async Task<bool> WaitForProxyPort(CoreConfigContext? preContext, bool managed, CancellationToken token, int? portOverride = null)
    {
        if (preContext is null && portOverride is null)
        {
            return true;
        }
        if (preContext is not null && !preContext.IsTunEnabled && portOverride is null)
        {
            return true;
        }

        using var rootCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        rootCts.CancelAfter(Global.LocalFetch);
        var rootToken = rootCts.Token;

        var port = portOverride ?? preContext!.Node.Port;
        // SOCKS5 client greeting: VER=5, NMETHODS=1, METHOD=0x00 (no auth)
        ReadOnlyMemory<byte> greeting = new byte[] { 0x05, 0x01, 0x00 };
        var buf = new byte[2];

        while (!rootToken.IsCancellationRequested)
        {
            using var tcp = new TcpClient();
            using var attemptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(rootToken, attemptCts.Token);
            var linkedToken = linkedCts.Token;
            try
            {
                await tcp.ConnectAsync(Global.Loopback, port, linkedToken);
                if (managed)
                {
                    // The managed bridge uses username/password auth; a TCP
                    // connect is enough to know Xray is listening. Do not send
                    // an unauthenticated SOCKS greeting to it.
                    return true;
                }

                var stream = tcp.GetStream();

                await stream.WriteAsync(greeting, linkedToken);

                var read = await stream.ReadAsync(buf.AsMemory(0, 2), linkedToken);

                // Server selection: VER=5, METHOD=0x00 — proxy is fully ready
                if (read == 2 && buf[0] == 0x05)
                {
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                if (!rootToken.IsCancellationRequested)
                {
                    continue;
                }
                token.ThrowIfCancellationRequested();
                Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                return false;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // Connection refused, proxy not ready yet, wait 50ms before retrying
                try
                {
                    await Task.Delay(50, rootToken);
                }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                    return false;
                }
            }
            catch
            {
                // Ignore other exceptions and continue
            }
        }
        return false;
    }

    #endregion Private

    #region Process

    /// <summary>
    ///     Decides whether a core launch must be elevated on non-Windows platforms.
    ///     The TUN state comes from the immutable <see cref="CoreConfigContext" /> snapshot that
    ///     generated the config, never from the live mutable config: the generated config and the
    ///     launch mode must always agree, even if TUN is toggled while a reload is in flight.
    /// </summary>
    public static bool ShouldRunAsSudo(bool isTunLaunch, ECoreType? coreType, bool isNonWindows)
    {
        return isTunLaunch
            && coreType is ECoreType.sing_box or ECoreType.mihomo or ECoreType.Xray
            && isNonWindows;
    }

    private async Task<ProcessService?> RunProcess(CoreInfo? coreInfo, string configPath, bool displayLog, bool mayNeedSudo, bool isTunLaunch = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var fileName = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);
        if (fileName.IsNullOrEmpty())
        {
            await UpdateFunc(mayNeedSudo, msg);
            return null;
        }

        try
        {
            if (mayNeedSudo
                && ShouldRunAsSudo(isTunLaunch, coreInfo.CoreType, Utils.IsNonWindows()))
            {
                _linuxSudo = true;
                await CoreAdminManager.Instance.Init(_config, _updateFunc);
                Task<ProcessService?> launch;
                lock (_requestGate)
                {
                    token.ThrowIfCancellationRequested();
                    launch = CoreAdminManager.Instance.RunProcessAsLinuxSudo(fileName, coreInfo, configPath);
                }
                return await launch;
            }

            return await RunProcessNormal(fileName, coreInfo, configPath, displayLog, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(mayNeedSudo, ex.Message);
            return null;
        }
    }

    private async Task<ProcessService?> RunProcessNormal(string fileName, CoreInfo? coreInfo, string configPath, bool displayLog, CancellationToken token)
    {
        var environmentVars = new Dictionary<string, string>();
        foreach (var kv in coreInfo.Environment)
        {
            environmentVars[kv.Key] = string.Format(kv.Value, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath);
        }

        var procService = new ProcessService(
            fileName: fileName,
            arguments: string.Format(coreInfo.Arguments, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath),
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: displayLog,
            redirectInput: false,
            environmentVars: environmentVars,
            updateFunc: _updateFunc
        );

        try
        {
            Task launch;
            lock (_requestGate)
            {
                token.ThrowIfCancellationRequested();
                // The normal ProcessService starts its process synchronously here.
                launch = procService.StartAsync();
            }
            await launch;
            await Task.Delay(100, token);
            if (procService.HasExited)
            {
                Logging.SaveLog($"{_tag}: {coreInfo?.CoreType} exited during startup (pid={procService.Id}, exitCode={procService.ExitCode?.ToString() ?? "unknown"}); recent output:\n{procService.GetRecentOutput()}");
                throw new InvalidOperationException(ResUI.FailedToRunCore);
            }
            AddProcessJob(procService.Handle);
            Logging.SaveLog($"{_tag}: {coreInfo?.CoreType} started, pid={procService.Id}");
            return procService;
        }
        catch
        {
            await StopProcessAsync(procService);
            throw;
        }
    }

    private readonly object _jobLock = new();

    private void AddProcessJob(nint processHandle)
    {
        if (!Utils.IsWindows())
        {
            return;
        }
        // On Windows Xray and Mihomo start in parallel, so this method is
        // called concurrently. Creating the job outside a lock could create two
        // job objects: the losing object becomes unreachable, its finalizer
        // closes the handle, and KILL_ON_JOB_CLOSE terminates the core assigned
        // to it a few seconds after a successful start. That was the random
        // "unexpected main-core exit after 8s" (no core stderr). Keep exactly
        // one job object for the lifetime of the manager.
        lock (_jobLock)
        {
            try
            {
                _processJob ??= new WindowsJobService();
                _processJob.AddProcess(processHandle);
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{_tag}: could not assign core process to Windows job: {ex.GetType().Name}");
            }
        }
    }

    #endregion Process
}
