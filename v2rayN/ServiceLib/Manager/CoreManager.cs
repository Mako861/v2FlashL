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
    private Func<bool, string, Task>? _updateFunc;
    private const string _tag = "CoreHandler";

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
    public async Task<bool> LoadCore(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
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
        var token = load.Token;
        var managed = mainContext?.Node.PreSocksPort == V2FlashLConstants.PreSocksSentinel;
        var usesTun = mainContext?.IsTunEnabled == true || preContext?.IsTunEnabled == true;
        var stoppedOldPair = false;
        var started = false;
        string? candidateMain = null;
        string? candidatePre = null;
        try
        {
            CheckLoad();
            // A reload is a user action: clear any block left by a previous failure.
            try
            {
                await V2FlashLHost.Current.DisarmHardKillSwitchAsync();
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
            CheckLoad();

            if (mainContext == null)
            {
                await UpdateFunc(true, "Не удалось построить конфигурацию. Проверьте активный профиль и настройки TUN.");
                return false;
            }

            var node = mainContext.Node;
            var preCoreType = preContext?.RunCoreType;
            if (managed && (!V2FlashLHost.Current.IsEnabled || !V2FlashLHost.Current.CanStartTun ||
                            preContext is not { IsTunEnabled: true, RunCoreType: ECoreType.mihomo }))
            {
                await UpdateFunc(true, "A managed v2FlashL profile requires the v2FlashL TUN host and a Mihomo pre-core.");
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
            if (mainContext.RunCoreType == ECoreType.Xray && !await ValidateConfigAsync(ECoreType.Xray, candidateMain, token))
            {
                await UpdateFunc(true, "Конфигурация Xray не прошла проверку. Проверьте профиль и настройки Xray (работающее подключение не остановлено).");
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
                if (preCoreType == ECoreType.mihomo && !await ValidateConfigAsync(ECoreType.mihomo, candidatePre, token))
                {
                    await UpdateFunc(true, "Конфигурация Mihomo не прошла проверку. Проверьте пользовательские правила и обновите подписку (работающее подключение не остановлено).");
                    return false;
                }
            }

            CheckLoad();
            stoppedOldPair = true;
            await StopPairAsync();
            CheckLoad();
            InstallCandidate(candidateMain, mainFile);
            if (candidatePre is not null) InstallCandidate(candidatePre, preFile);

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
            if (!await CoreStart(mainContext, token)) return false;
            CheckLoad();
            var bridgeReady = await WaitForProxyPort(preContext, managed, token);
            CheckLoad();
            if (managed && !bridgeReady)
            {
                await UpdateFunc(true, ResUI.FailedToRunCore);
                return false;
            }
            if (!await CoreStartPreService(preContext, token)) return false;
            CheckLoad();

            if (_processService is not { HasExited: false } || (preContext is not null && _processPreService is not { HasExited: false }))
            {
                await UpdateFunc(true, ResUI.FailedToRunCore);
                return false;
            }

            await V2FlashLHost.Current.OnCoreStartedAsync(managed ? preContext : null);
            await UpdateFunc(true, node.GetSummary());
            lock (_requestGate)
            {
                CheckLoad();
                AppManager.Instance.RunningCoreType = preCoreType ?? mainContext.RunCoreType;
                IsManagedCoreRunning = managed;
                _startedAtUtc = DateTime.UtcNow;
                SubscribeExits();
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
                if (!started && stoppedOldPair)
                {
                    // Clean up any partial pair before another lifecycle operation enters.
                    await StopPairAsync();
                    if (!token.IsCancellationRequested && !TunWasDisabled())
                        await V2FlashLHost.Current.OnCoreFailedAsync("start-failed");
                }
                else if (IsCurrentGeneration(generation))
                {
                    // Catch an exit during subscription or during a rejected reload.
                    var exited = _processPreService is { HasExited: true } ? _processPreService
                        : _processService is { HasExited: true } ? _processService : null;
                    if (exited is not null) _ = HandleUnexpectedExitAsync(exited, generation);
                }
            }
            finally
            {
                DeleteCandidate(candidateMain);
                DeleteCandidate(candidatePre);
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

    private static string CandidatePath(string target)
        => Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)}.candidate-{Guid.NewGuid():N}{Path.GetExtension(target)}");

    private static void InstallCandidate(string candidate, string target)
    {
        if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
        File.Move(candidate, target, overwrite: true);
    }

    private static void DeleteCandidate(string? candidate)
    {
        if (candidate is null) return;
        try
        {
            if (File.Exists(candidate)) File.SetAttributes(candidate, FileAttributes.Normal);
            File.Delete(candidate);
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: could not remove candidate config: {ex.GetType().Name}");
        }
    }

    private static async Task<bool> ValidateConfigAsync(ECoreType coreType, string configFile, CancellationToken token)
    {
        try
        {
            var info = CoreInfoManager.Instance.GetCoreInfo(coreType);
            var exe = info is null ? null : CoreInfoManager.Instance.GetCoreExecFile(info, out _);
            if (string.IsNullOrEmpty(exe))
            {
                Logging.SaveLog($"{_tag}: {coreType} binary not found, config validation skipped");
                return true;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Utils.GetBinConfigPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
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
                if (process.ExitCode == 0) return true;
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
        return false;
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

        await StopProcessAsync(main);
        await StopProcessAsync(pre);
        IsManagedCoreRunning = false;
        AppManager.Instance.RunningCoreType = default;
        await V2FlashLHost.Current.OnCoreStoppedAsync();
    }

    private static async Task StopProcessAsync(ProcessService? process)
    {
        if (process is null) return;
        try
        {
            using (process) await process.StopAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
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
        // Give an explicit stop/reload a chance to invalidate this exit.
        await Task.Delay(1000);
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
            if (unstable)
            {
                Logging.SaveLog($"{_tag}: {role} exited {stableFor.TotalSeconds:F1}s after start; unstable start");
                await UpdateFunc(true, "Ядро v2FlashL не смогло стабильно запуститься. Проверьте правила и конфигурацию; блокировка сети не включается.");
            }
            else
            {
                Logging.SaveLog($"{_tag}: unexpected {role} exit after {stableFor.TotalSeconds:F0}s; stopping both cores (fail-closed).");
                await UpdateFunc(true, "Ядро v2FlashL остановилось неожиданно. Соединение остановлено (fail-closed).");
            }
            if (IsCurrentExit()) await V2FlashLHost.Current.OnCoreFailedAsync(unstable ? "unstable-start" : "unexpected-core-exit");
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

        if (_processService is not { HasExited: false })
        {
            await UpdateFunc(true, ResUI.FailedToRunCore);
            return false;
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

    private static async Task<bool> WaitForProxyPort(CoreConfigContext? preContext, bool managed, CancellationToken token)
    {
        if (preContext is null)
        {
            return true;
        }
        if (!preContext.IsTunEnabled)
        {
            return true;
        }

        using var rootCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        rootCts.CancelAfter(Global.LocalFetch);
        var rootToken = rootCts.Token;

        var port = preContext.Node.Port;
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
            if (procService.HasExited) throw new InvalidOperationException(ResUI.FailedToRunCore);
            AddProcessJob(procService.Handle);
            return procService;
        }
        catch
        {
            await StopProcessAsync(procService);
            throw;
        }
    }

    private void AddProcessJob(nint processHandle)
    {
        if (Utils.IsWindows())
        {
            _processJob ??= new();
            try
            {
                _processJob?.AddProcess(processHandle);
            }
            catch { }
        }
    }

    #endregion Process
}
