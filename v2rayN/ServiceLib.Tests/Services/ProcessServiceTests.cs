namespace ServiceLib.Tests.Services;

/// <summary>
/// Real-process tests for ProcessService.StopAsync: only harmless processes
/// started by the test itself are used (sleep, or sh with a sleep child); no
/// foreign process is ever touched. Unix-only because the fixtures are
/// /bin/sleep and /bin/sh.
/// </summary>
[NotInParallel]
public class ProcessServiceTests
{
    private const string SleepBinary = "/bin/sleep";
    private const string ShellBinary = "/bin/sh";

    [Test]
    public async Task StopAsync_KillsProcessAndReportsSuccess()
    {
        RequireUnixShell();
        using var service = CreateService(SleepBinary, "30");
        await service.StartAsync();
        var pid = service.Id;
        await service.HasExited.Should().BeFalse();

        var stopped = await service.StopAsync();

        await stopped.Should().BeTrue();
        await service.HasExited.Should().BeTrue();
        await IsProcessRunning(pid).Should().BeFalse();
    }

    [Test]
    public async Task StopAsync_RepeatedAndConcurrentCalls_AreIdempotent()
    {
        RequireUnixShell();
        using var service = CreateService(SleepBinary, "30");
        await service.StartAsync();
        var pid = service.Id;

        // Two concurrent stop requests must be serialized and both report true.
        var results = await Task.WhenAll(service.StopAsync(), service.StopAsync());
        await results[0].Should().BeTrue();
        await results[1].Should().BeTrue();
        await service.HasExited.Should().BeTrue();
        await IsProcessRunning(pid).Should().BeFalse();

        // Repeated calls after the handle was released keep reporting the result.
        await (await service.StopAsync()).Should().BeTrue();
        await (await service.StopAsync()).Should().BeTrue();
        await service.HasExited.Should().BeTrue();
    }

    [Test]
    public async Task StopAsync_WhenProcessAlreadyExited_ReturnsTrue()
    {
        RequireUnixShell();
        using var service = CreateService(SleepBinary, "0");
        await service.StartAsync();
        var exited = await WaitUntilAsync(() => service.HasExited, TimeSpan.FromSeconds(5));
        await exited.Should().BeTrue();

        var stopped = await service.StopAsync();

        await stopped.Should().BeTrue();
        await service.HasExited.Should().BeTrue();
    }

    [Test]
    public async Task Dispose_KillsRunningProcessAndIsIdempotent()
    {
        RequireUnixShell();
        var service = CreateService(SleepBinary, "30");
        await service.StartAsync();
        var pid = service.Id;

        service.Dispose();
        service.Dispose();

        await service.HasExited.Should().BeTrue();
        await IsProcessRunning(pid).Should().BeFalse();
        // StopAsync after Dispose still reports the confirmed stop.
        await (await service.StopAsync()).Should().BeTrue();
    }

    [Test]
    public async Task CapturesRecentOutputAndExitCode_WhenCoreExitsOnItsOwn()
    {
        RequireUnixShell();
        using var service = CreateService(ShellBinary, "-c \"echo core-crash-line; exit 7\"");
        await service.StartAsync();

        var exited = await WaitUntilAsync(() => service.HasExited && service.ExitCode is not null, TimeSpan.FromSeconds(5));
        await exited.Should().BeTrue();
        var captured = await WaitUntilAsync(() => service.GetRecentOutput().Contains("core-crash-line"), TimeSpan.FromSeconds(5));
        await captured.Should().BeTrue();
        await Assert.That(service.ExitCode).IsEqualTo(7);
    }

    [Test]
    public async Task StopAsync_KillsDescendantProcesses_NotOnlyTheRoot()
    {
        RequireUnixShell();
        var pidFile = Path.Combine(Path.GetTempPath(), $"v2rayn-process-tree-{Guid.NewGuid():N}.pid");
        // sh waits for a background child; the child PID is recorded so the
        // test can verify that Kill(entireProcessTree: true) really took it out.
        var script = $"sleep 30 & echo $! > '{pidFile}'; wait";
        using var service = CreateService(ShellBinary, $"-c \"{script}\"");
        try
        {
            await service.StartAsync();
            var rootPid = service.Id;
            await service.HasExited.Should().BeFalse();

            var childPid = await WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(5));
            await (childPid > 0).Should().BeTrue();
            await IsProcessRunning(childPid).Should().BeTrue();

            var stopped = await service.StopAsync();

            await stopped.Should().BeTrue();
            await service.HasExited.Should().BeTrue();
            await IsProcessRunning(rootPid).Should().BeFalse();
            await IsProcessRunning(childPid).Should().BeFalse();
        }
        finally
        {
            TryDelete(pidFile);
        }
    }

    private static void RequireUnixShell()
    {
        Skip.When(!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS(), "Process tests use Unix /bin/sleep and /bin/sh.");
        Skip.When(!File.Exists(SleepBinary), "/bin/sleep is not available.");
        Skip.When(!File.Exists(ShellBinary), "/bin/sh is not available.");
    }

    private static ProcessService CreateService(string fileName, string arguments, ConcurrentQueue<string>? logs = null)
    {
        Func<bool, string, Task> updateFunc = (_, message) =>
        {
            logs?.Enqueue(message);
            return Task.CompletedTask;
        };
        return new ProcessService(
            fileName: fileName,
            arguments: arguments,
            workingDirectory: Path.GetTempPath(),
            displayLog: true,
            redirectInput: false,
            environmentVars: null,
            updateFunc: updateFunc);
    }

    private static async Task<int> WaitForPidFileAsync(string path, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (File.Exists(path))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(path);
                    if (int.TryParse(text.Trim(), out var pid) && pid > 0)
                    {
                        return pid;
                    }
                }
                catch (IOException)
                {
                    // The shell may still be writing the file.
                }
            }
            await Task.Delay(50);
        }
        return -1;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(50);
        }
        return condition();
    }

    /// <summary>
    /// Reports whether the PID belongs to a live process. On Linux a zombie
    /// (terminated but not reaped) counts as dead, matching what the stop path
    /// guarantees; elsewhere Process.GetProcessById is used.
    /// </summary>
    private static bool IsProcessRunning(int pid)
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
                return closeIndex >= 0
                       && closeIndex + 2 < stat.Length
                       && stat[closeIndex + 2] is not ('Z' or 'X' or 'x');
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
