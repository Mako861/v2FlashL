using System.Collections.Concurrent;

namespace ServiceLib.Services;

public class ProcessService : IDisposable
{
    private static readonly string _tag = "ProcessService";
    private static readonly TimeSpan StopFirstWaitTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StopRetryWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisposeFirstWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisposeRetryWaitTimeout = TimeSpan.FromSeconds(1);
    private const int RecentOutputLimit = 80;

    private readonly Process _process;
    private readonly Func<bool, string, Task>? _updateFunc;
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private bool _isDisposed;
    private int _processDisposed;
    private int _pid = -1;
    private string? _name;
    private bool _exitObserved;
    private bool _lastStopSucceeded;
    private DataReceivedEventHandler? _outputHandler;
    private DataReceivedEventHandler? _errorHandler;
    private readonly ConcurrentQueue<string> _recentOutput = new();
    private int _exitCode = int.MinValue;

    public int Id => _pid >= 0 ? _pid : _process.Id;
    public IntPtr Handle => _process.Handle;

    /// <summary>Exit code captured when the process exited unexpectedly.</summary>
    public int? ExitCode => _exitCode == int.MinValue ? null : _exitCode;

    /// <summary>
    /// Last lines written by the core to stdout/stderr (bounded ring buffer).
    /// Logged by CoreManager on an unexpected exit/startup failure so a crash
    /// can be diagnosed from the application log, not only from the UI panel.
    /// </summary>
    public string GetRecentOutput()
    {
        var lines = _recentOutput.ToArray();
        return lines.Length == 0 ? "(no output captured)" : string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// True when the process has exited. Once the process handle has been
    /// released (after a successful stop or Dispose) the last observed state is
    /// returned instead of throwing <see cref="ObjectDisposedException" />.
    /// </summary>
    public bool HasExited
    {
        get
        {
            if (Volatile.Read(ref _processDisposed) != 0)
            {
                return Volatile.Read(ref _exitObserved);
            }
            try
            {
                var exited = _process.HasExited;
                if (exited)
                {
                    Volatile.Write(ref _exitObserved, true);
                }
                return exited;
            }
            catch (ObjectDisposedException)
            {
                return Volatile.Read(ref _exitObserved);
            }
        }
    }

    /// <summary>Raised when the process exits (unexpected or not).</summary>
    public event Action<ProcessService>? Exited;

    public ProcessService(
        string fileName,
        string arguments,
        string workingDirectory,
        bool displayLog,
        bool redirectInput,
        Dictionary<string, string>? environmentVars,
        Func<bool, string, Task>? updateFunc)
    {
        _updateFunc = updateFunc;

        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = displayLog,
                RedirectStandardError = displayLog,
                CreateNoWindow = true,
                StandardOutputEncoding = displayLog ? Encoding.UTF8 : null,
                StandardErrorEncoding = displayLog ? Encoding.UTF8 : null,
            },
            EnableRaisingEvents = true
        };

        if (environmentVars != null)
        {
            foreach (var kv in environmentVars)
            {
                _process.StartInfo.Environment[kv.Key] = kv.Value;
            }
        }

        _process.Exited += OnProcessExited;
        if (displayLog)
        {
            RegisterEventHandlers();
        }
    }

    public async Task StartAsync(string pwd = null)
    {
        _process.Start();
        _pid = _process.Id;
        TryCaptureProcessName();

        if (_process.StartInfo.RedirectStandardOutput)
        {
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        if (_process.StartInfo.RedirectStandardInput)
        {
            await Task.Delay(10);
            await _process.StandardInput.WriteLineAsync(pwd);
        }
    }

    /// <summary>
    /// Stops the process together with its entire descendant tree.
    /// Returns true only when the process is confirmed exited; false means the
    /// process may still be running and the caller must treat the stop as a
    /// failure (PID, name and timeout are logged). No exception escapes.
    /// The optional token only cancels waiting for another stop/Dispose that is
    /// already in progress; in that case the current exit state is returned.
    /// </summary>
    public async Task<bool> StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _stopGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return SafeHasExited();
        }

        try
        {
            if (Volatile.Read(ref _processDisposed) != 0)
            {
                // A previous StopAsync/Dispose already released the handle.
                return Volatile.Read(ref _exitObserved) || Volatile.Read(ref _lastStopSucceeded);
            }

            if (SafeHasExited())
            {
                Volatile.Write(ref _exitObserved, true);
                Volatile.Write(ref _lastStopSucceeded, true);
                DisposeProcessObject();
                return true;
            }

            var pid = _pid >= 0 ? _pid : SafeId();
            var name = SafeProcessName();

            try
            {
                var stopped = await KillAndWaitAsync(pid, name, StopFirstWaitTimeout).ConfigureAwait(false);
                if (!stopped)
                {
                    // A single kill can lose a race with a freshly spawned child
                    // or with a process that is still tearing down; retry the
                    // whole tree and give it a bounded second chance.
                    Logging.SaveLog($"{_tag}: process {pid} ({name}) did not exit within {StopFirstWaitTimeout.TotalSeconds:F0} s after Kill(entireProcessTree); retrying kill");
                    stopped = await KillAndWaitAsync(pid, name, StopRetryWaitTimeout).ConfigureAwait(false);
                }

                if (!stopped)
                {
                    Logging.SaveLog($"{_tag}: could not stop process {pid} ({name}) after retry ({StopRetryWaitTimeout.TotalSeconds:F0} s); it may still be running");
                    Volatile.Write(ref _exitObserved, SafeHasExited());
                    Volatile.Write(ref _lastStopSucceeded, false);
                    return false;
                }

                Volatile.Write(ref _exitObserved, true);
                Volatile.Write(ref _lastStopSucceeded, true);
                // The process is confirmed dead; release the OS handle now so
                // callers that do not wrap us in `using` do not leak it.
                DisposeProcessObject();
                return true;
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"{_tag}: error while stopping process {pid} ({name})", ex);
                await NotifyFailureAsync(ex).ConfigureAwait(false);
                Volatile.Write(ref _exitObserved, SafeHasExited());
                Volatile.Write(ref _lastStopSucceeded, false);
                return false;
            }
        }
        finally
        {
            _stopGate.Release();
        }
    }

    private async Task<bool> KillAndWaitAsync(int pid, string name, TimeSpan timeout)
    {
        KillProcessTree(pid, name);
        return await WaitForExitAsync(timeout).ConfigureAwait(false);
    }

    private void KillProcessTree(int pid, string name)
    {
        if (Volatile.Read(ref _processDisposed) != 0)
        {
            return;
        }

        try
        {
            // Terminates the root process and every descendant on Windows,
            // Linux and macOS. Previous code only did this on non-Windows and
            // then killed the root separately, leaving children behind.
            _process.Kill(entireProcessTree: true);
            return;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: Kill(entireProcessTree) failed for process {pid} ({name}): {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            // Kill(true) throws when at least one descendant could not be
            // terminated; the root itself may still be alive, so fall back to
            // killing the root. Any failure is logged above.
            _process.Kill();
        }
        catch (Exception ex)
        {
            if (!SafeHasExited())
            {
                Logging.SaveLog($"{_tag}: Kill failed for process {pid} ({name}): {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        if (Volatile.Read(ref _processDisposed) != 0)
        {
            return SafeHasExited();
        }

        var milliseconds = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        try
        {
            // WaitForExit(milliseconds) waits only for the process handle. It
            // deliberately does not wait for redirected stdout/stderr EOF (the
            // parameterless WaitForExit and WaitForExitAsync do): a descendant
            // that inherited the pipe must not keep the stop path hanging.
            var exited = await Task.Run(() => _process.WaitForExit(milliseconds)).ConfigureAwait(false);
            if (exited || SafeHasExited())
            {
                Volatile.Write(ref _exitObserved, true);
                return true;
            }
            return false;
        }
        catch (ObjectDisposedException)
        {
            return SafeHasExited();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return SafeHasExited();
        }
    }

    private bool WaitForExitSync(TimeSpan timeout)
    {
        if (Volatile.Read(ref _processDisposed) != 0)
        {
            return SafeHasExited();
        }

        var milliseconds = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
        try
        {
            var exited = _process.WaitForExit(milliseconds);
            if (exited || SafeHasExited())
            {
                Volatile.Write(ref _exitObserved, true);
                return true;
            }
            return false;
        }
        catch (ObjectDisposedException)
        {
            return SafeHasExited();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return SafeHasExited();
        }
    }

    private bool SafeHasExited()
    {
        try
        {
            return HasExited;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return Volatile.Read(ref _exitObserved);
        }
    }

    private int SafeId()
    {
        try
        {
            return _process.Id;
        }
        catch
        {
            return -1;
        }
    }

    private void TryCaptureProcessName()
    {
        try
        {
            var name = _process.ProcessName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                _name = name;
            }
        }
        catch
        {
            // The name is diagnostic only; it may be unavailable for a process
            // that exits immediately or when /proc is restricted.
        }
    }

    private string SafeProcessName()
    {
        if (!string.IsNullOrWhiteSpace(_name))
        {
            return _name;
        }
        TryCaptureProcessName();
        return string.IsNullOrWhiteSpace(_name) ? "unknown" : _name;
    }

    private async Task NotifyFailureAsync(Exception ex)
    {
        try
        {
            if (_updateFunc is not null)
            {
                await _updateFunc(true, ex.Message);
            }
        }
        catch
        {
            // A UI callback failure must not change the stop result.
        }
    }

    private void DisposeProcessObject()
    {
        if (Interlocked.Exchange(ref _processDisposed, 1) != 0)
        {
            return;
        }

        try
        {
            _process.Dispose();
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }

    private void RegisterEventHandlers()
    {
        void dataHandler(object sender, DataReceivedEventArgs e)
        {
            if (e.Data.IsNotEmpty())
            {
                _recentOutput.Enqueue(e.Data);
                while (_recentOutput.Count > RecentOutputLimit && _recentOutput.TryDequeue(out _))
                {
                }
                _ = _updateFunc?.Invoke(false, e.Data + Environment.NewLine);
            }
        }

        _outputHandler = dataHandler;
        _errorHandler = dataHandler;
        _process.OutputDataReceived += dataHandler;
        _process.ErrorDataReceived += dataHandler;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        Volatile.Write(ref _exitObserved, true);
        try
        {
            _exitCode = _process.ExitCode;
        }
        catch
        {
            // Handle may already be released; the exit is still observed.
        }
        try
        {
            if (_outputHandler is not null) _process.OutputDataReceived -= _outputHandler;
            if (_errorHandler is not null) _process.ErrorDataReceived -= _errorHandler;
        }
        catch
        {
        }

        try
        {
            Exited?.Invoke(this);
        }
        catch
        {
            // Never let a subscriber break process cleanup.
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _isDisposed))
        {
            return;
        }

        try
        {
            _stopGate.Wait();
            try
            {
                if (Volatile.Read(ref _isDisposed))
                {
                    return;
                }

                if (Volatile.Read(ref _processDisposed) == 0)
                {
                    if (SafeHasExited())
                    {
                        Volatile.Write(ref _exitObserved, true);
                        Volatile.Write(ref _lastStopSucceeded, true);
                    }
                    else
                    {
                        StopForDispose();
                    }
                }

                DisposeProcessObject();
                _isDisposed = true;
            }
            finally
            {
                _stopGate.Release();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            // Release the OS handle even if the graceful path failed; the
            // failure was already logged by StopForDispose.
            try
            {
                DisposeProcessObject();
            }
            catch
            {
            }
            _isDisposed = true;
        }
        finally
        {
            GC.SuppressFinalize(this);
        }
    }

    private void StopForDispose()
    {
        var pid = _pid >= 0 ? _pid : SafeId();
        var name = SafeProcessName();
        var exited = false;
        try
        {
            KillProcessTree(pid, name);
            // Bounded synchronous waits: WaitForExit(milliseconds) never waits
            // for redirected output EOF, so a stray descendant holding the pipe
            // cannot hang Dispose.
            exited = WaitForExitSync(DisposeFirstWaitTimeout);
            if (!exited)
            {
                Logging.SaveLog($"{_tag}: process {pid} ({name}) did not exit within {DisposeFirstWaitTimeout.TotalSeconds:F0} s during Dispose; retrying kill");
                KillProcessTree(pid, name);
                exited = WaitForExitSync(DisposeRetryWaitTimeout);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: error while stopping process {pid} ({name}) during Dispose", ex);
            exited = SafeHasExited();
        }

        if (exited)
        {
            Volatile.Write(ref _exitObserved, true);
            Volatile.Write(ref _lastStopSucceeded, true);
            return;
        }

        Logging.SaveLog($"{_tag}: could not stop process {pid} ({name}) during Dispose; it may still be running");
        Volatile.Write(ref _exitObserved, SafeHasExited());
        Volatile.Write(ref _lastStopSucceeded, false);
    }
}
