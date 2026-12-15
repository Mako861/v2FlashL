using CliWrap;
using CliWrap.Buffered;

namespace ServiceLib.Manager;

public class CoreAdminManager
{
    private static readonly Lazy<CoreAdminManager> _instance = new(() => new());
    public static CoreAdminManager Instance => _instance.Value;
    private static readonly TimeSpan _sudoKillWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _sudoKillRetryWaitTimeout = TimeSpan.FromSeconds(2);
    private const int _sudoKillPollIntervalMs = 100;
    private const string _tag = "CoreAdminHandler";
    private Config _config;
    private Func<bool, string, Task>? _updateFunc;
    private int _linuxSudoPid = -1;
    private ProcessService? _linuxSudoProcess;

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        if (_config != null)
        {
            return;
        }
        _config = config;
        _updateFunc = updateFunc;

        await Task.CompletedTask;
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }

    public async Task<ProcessService?> RunProcessAsLinuxSudo(string fileName, CoreInfo coreInfo, string configPath)
    {
        if (Volatile.Read(ref _linuxSudoPid) >= 0)
        {
            // A previous elevated core was never confirmed dead (for example,
            // the kill script failed). Do not silently overwrite its PID and
            // orphan it: retry termination first and refuse to start a second
            // elevated core while the old one may still be alive.
            var previousPid = Volatile.Read(ref _linuxSudoPid);
            var previousStopped = await KillProcessAsLinuxSudo();
            if (!previousStopped)
            {
                Logging.SaveLog($"{_tag}: cannot start a new sudo core: previous sudo process {previousPid} is still alive");
                throw new Exception(ResUI.FailedToRunCore);
            }
        }

        StringBuilder sb = new();
        sb.AppendLine("#!/bin/bash");
        var cmdLine = $"{fileName.AppendQuotes()} {string.Format(coreInfo.Arguments, Utils.GetBinConfigPath(configPath).AppendQuotes())}";

        // Passing environment variables to the sudo command, here it only xray or sing-box.
        if (coreInfo.Environment.Count > 0)
        {
            var envArgs = string.Join(" ", coreInfo.Environment.Where(kv => kv.Value.IsNotEmpty()).Select(kv => $"{kv.Key}={kv.Value.AppendQuotes()}"));
            sb.AppendLine($"exec sudo -S -- env {envArgs} {cmdLine}");
        }
        else
        {
            sb.AppendLine($"exec sudo -S -- {cmdLine}");
        }

        var shFilePath = await FileUtils.CreateLinuxShellFile("run_as_sudo.sh", sb.ToString(), true);

        var procService = new ProcessService(
            fileName: shFilePath,
            arguments: "",
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: true,
            redirectInput: true,
            environmentVars: null,
            updateFunc: _updateFunc
        );

        await procService.StartAsync(AppManager.Instance.LinuxSudoPwd);

        if (procService is null or { HasExited: true })
        {
            throw new Exception(ResUI.FailedToRunCore);
        }
        _linuxSudoProcess = procService;
        Volatile.Write(ref _linuxSudoPid, procService.Id);

        return procService;
    }

    /// <summary>
    /// Terminates the elevated core started by <see cref="RunProcessAsLinuxSudo"/>
    /// together with its descendant tree and waits until the process has really
    /// terminated. Returns true when termination is confirmed; false means the
    /// process may still be running (the failure is logged and the tracked PID
    /// is kept so a later call can retry). No exception is thrown.
    /// </summary>
    public async Task<bool> KillProcessAsLinuxSudo()
    {
        var pid = Volatile.Read(ref _linuxSudoPid);
        var tracked = _linuxSudoProcess;
        if (pid < 0 && tracked is not null)
        {
            pid = SafeGetId(tracked);
        }
        if (pid < 0)
        {
            ClearLinuxSudoState();
            return true;
        }

        if (!IsProcessAlive(pid, tracked))
        {
            // The process is already gone; never feed a stale PID (which may
            // have been recycled) to the kill script.
            ClearLinuxSudoState();
            return true;
        }

        try
        {
            var scriptOk = await RunKillAsSudoScriptAsync(pid);
            var exited = await WaitForProcessExitAsync(pid, tracked, _sudoKillWaitTimeout);
            if (!exited)
            {
                Logging.SaveLog($"{_tag}: sudo process {pid} is still alive {_sudoKillWaitTimeout.TotalSeconds:F0} s after the kill script (scriptOk={scriptOk}); retrying kill");
                scriptOk = await RunKillAsSudoScriptAsync(pid);
                exited = await WaitForProcessExitAsync(pid, tracked, _sudoKillRetryWaitTimeout);
            }

            if (!exited)
            {
                Logging.SaveLog($"{_tag}: failed to terminate sudo process {pid} after retry (scriptOk={scriptOk}); keeping PID for a later retry");
                return false;
            }

            ClearLinuxSudoState();
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            // The script may have terminated the process before throwing (for
            // example, a non-zero exit code after a successful kill).
            var exited = await WaitForProcessExitAsync(pid, tracked, _sudoKillRetryWaitTimeout);
            if (exited)
            {
                ClearLinuxSudoState();
                return true;
            }
            Logging.SaveLog($"{_tag}: failed to confirm termination of sudo process {pid}; keeping PID for a later retry");
            return false;
        }
    }

    private async Task<bool> RunKillAsSudoScriptAsync(int pid)
    {
        try
        {
            var shellFileName = Utils.IsMacOS() ? Global.KillAsSudoOSXShellFileName : Global.KillAsSudoLinuxShellFileName;
            var shFilePath = await FileUtils.CreateLinuxShellFile("kill_as_sudo.sh", EmbedUtils.GetEmbedText(shellFileName), true);
            if (shFilePath.Contains(' '))
            {
                shFilePath = shFilePath.AppendQuotes();
            }
            var arg = new List<string>() { "-c", $"sudo -S {shFilePath} {pid}" };
            var result = await Cli.Wrap(Global.LinuxBash)
                .WithArguments(arg)
                .WithStandardInputPipe(PipeSource.FromString(AppManager.Instance.LinuxSudoPwd))
                .ExecuteBufferedAsync();

            await UpdateFunc(false, result.StandardOutput.ToString());
            if (!string.IsNullOrWhiteSpace(result.StandardError.ToString()))
            {
                Logging.SaveLog($"{_tag}: kill sudo script stderr for PID {pid}: {result.StandardError.ToString().Trim()}");
            }
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: kill sudo script failed for PID {pid}", ex);
            return false;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, ProcessService? tracked, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (!IsProcessAlive(pid, tracked))
            {
                return true;
            }
            var remaining = timeout - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return !IsProcessAlive(pid, tracked);
            }
            var delayMs = (int)Math.Clamp(remaining.TotalMilliseconds, 1, _sudoKillPollIntervalMs);
            await Task.Delay(delayMs);
        }
    }

    /// <summary>
    /// Best-effort liveness check that treats a zombie (terminated but not yet
    /// reaped) as dead. On Linux /proc/&lt;pid&gt;/stat gives the exact state;
    /// elsewhere the tracked child process (which reaps it) is preferred.
    /// </summary>
    private static bool IsProcessAlive(int pid, ProcessService? tracked)
    {
        if (pid <= 0)
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var closeIndex = stat.LastIndexOf(')');
                if (closeIndex >= 0 && closeIndex + 2 < stat.Length)
                {
                    var state = stat[closeIndex + 2];
                    return state is not ('Z' or 'X' or 'x');
                }
                return false;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
                // /proc may be restricted (hidepid); fall through to the
                // managed check below.
            }
        }

        if (tracked is not null)
        {
            try
            {
                return !tracked.HasExited;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
            }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // No process with this PID.
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            // Unknown state: assume alive so that the kill script is not skipped.
            return true;
        }
    }

    private void ClearLinuxSudoState()
    {
        Volatile.Write(ref _linuxSudoPid, -1);
        _linuxSudoProcess = null;
    }

    private static int SafeGetId(ProcessService? process)
    {
        if (process is null)
        {
            return -1;
        }
        try
        {
            return process.Id;
        }
        catch
        {
            return -1;
        }
    }
}
