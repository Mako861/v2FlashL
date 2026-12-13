namespace ServiceLib.Services;

public class ProcessService : IDisposable
{
    private static readonly string _tag = "ProcessService";
    private readonly Process _process;
    private readonly Func<bool, string, Task>? _updateFunc;
    private bool _isDisposed;
    private DataReceivedEventHandler? _outputHandler;
    private DataReceivedEventHandler? _errorHandler;

    public int Id => _process.Id;
    public IntPtr Handle => _process.Handle;
    public bool HasExited => _process.HasExited;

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

    public async Task StopAsync()
    {
        if (_process.HasExited)
        {
            return;
        }

        try
        {
            if (_process.StartInfo.RedirectStandardOutput)
            {
                try
                {
                    _process.CancelOutputRead();
                }
                catch { }
                try
                {
                    _process.CancelErrorRead();
                }
                catch { }
            }

            try
            {
                if (Utils.IsNonWindows())
                {
                    _process.Kill(true);
                }
            }
            catch { }

            try
            {
                _process.Kill();
            }
            catch { }

            // Do not let a new core start while the old process (and its TUN
            // device) is still shutting down. A timeout means the kill did not
            // take effect; this must be visible instead of silently ignored.
            var stopped = false;
            try
            {
                stopped = _process.WaitForExit(5000);
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
            if (!stopped)
            {
                Logging.SaveLog($"{_tag}: process {Id} did not exit within 5 s after kill; a new core may not start cleanly");
            }

            await Task.Delay(100);
        }
        catch (Exception ex)
        {
            await _updateFunc?.Invoke(true, ex.Message);
        }
    }

    private void RegisterEventHandlers()
    {
        void dataHandler(object sender, DataReceivedEventArgs e)
        {
            if (e.Data.IsNotEmpty())
            {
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
        if (_isDisposed)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    _process.CancelOutputRead();
                }
                catch { }
                try
                {
                    _process.CancelErrorRead();
                }
                catch { }

                _process.Kill();
            }

            _process.Dispose();
        }
        catch (Exception ex)
        {
            _updateFunc?.Invoke(true, ex.Message);
        }

        _isDisposed = true;
        GC.SuppressFinalize(this);
    }
}
