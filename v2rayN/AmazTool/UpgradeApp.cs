using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace AmazTool;

/// <summary>
/// Applies an update ZIP transactionally: the archive is fully extracted into a
/// staging directory, every existing target is backed up, and only then are the
/// staged files moved into place. A failure at any point rolls the installation
/// back, so a partially unzipped client is never started.
/// </summary>
internal class UpgradeApp
{
    private const string TestSkipStartEnv = "V2FL_AMAZTOOL_SKIP_START";

    private sealed record StagedFile(string SourcePath, string RelativePath, string TargetPath);

    public static void Upgrade(string fileName)
    {
        Console.WriteLine($"{Resx.Resource.StartUnzipping}\n{fileName}");

        Utils.Waiting(5);

        if (!File.Exists(fileName))
        {
            Console.WriteLine(Resx.Resource.UpgradeFileNotFound);
            return;
        }

        TerminateRunningApp();

        Console.WriteLine(Resx.Resource.StartUnzipping);

        var staging = Path.Combine(Path.GetTempPath(), $"v2flashl-update-{Guid.NewGuid():N}");
        var backup = Path.Combine(Path.GetTempPath(), $"v2flashl-backup-{Guid.NewGuid():N}");
        try
        {
            var staged = StageArchive(fileName, staging);
            ApplyStaged(staged, backup);
            CleanupDirectory(staging);
            CleanupDirectory(backup);
            Console.WriteLine(Resx.Resource.Restartv2rayN);
            Utils.Waiting(2);
            StartApp();
        }
        catch (Exception ex)
        {
            Console.WriteLine(Resx.Resource.FailedUpgrade + ex.Message);
            // ApplyStaged rolls back itself; this is a second safety net for a
            // failure between the backup directory creation and the apply loop.
            Rollback(backup);
            CleanupDirectory(staging);
            Console.WriteLine("Update was rolled back; starting the previous version.");
            Utils.Waiting(1);
            StartApp();
        }
    }

    private static void TerminateRunningApp()
    {
        Console.WriteLine(Resx.Resource.TryTerminateProcess);
        try
        {
            var existing = Process.GetProcessesByName(Utils.V2rayN);
            foreach (var pp in existing)
            {
                var path = pp.MainModule?.FileName ?? "";
                if (path.StartsWith(Utils.GetPath(Utils.V2rayN)))
                {
                    pp.Kill();
                    pp.WaitForExit(3000);
                }
            }
        }
        catch (Exception ex)
        {
            // Access may be denied without admin rights.
            Console.WriteLine(Resx.Resource.FailedTerminateProcess + ex.Message);
        }
    }

    /// <summary>
    /// Extracts the whole archive into a private staging directory and validates
    /// every path before anything is written to the installation directory.
    /// </summary>
    private static List<StagedFile> StageArchive(string fileName, string stagingRoot)
    {
        var result = new List<StagedFile>();
        var allowedBaseDir = Utils.StartupPath();
        var pathComparison = Utils.GetPathComparison();
        var rootComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        using var archive = ZipFile.OpenRead(fileName);

        var fileEntries = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .ToList();
        if (fileEntries.Count == 0)
        {
            throw new InvalidDataException("The update archive contains no files.");
        }

        // The release layout has exactly one top-level directory; AmazTool drops it.
        var roots = fileEntries
            .Select(e => e.FullName.Split('/')[0])
            .Distinct(rootComparer)
            .ToList();
        if (roots.Count != 1)
        {
            throw new InvalidDataException($"The update archive must contain exactly one top-level directory, found {roots.Count}.");
        }

        Directory.CreateDirectory(stagingRoot);
        foreach (var entry in fileEntries)
        {
            var segments = entry.FullName.Split('/');
            var relativePath = string.Join('/', segments[1..]);
            if (relativePath.Length == 0)
            {
                continue;
            }

            var targetPath = Utils.GetPath(relativePath);
            if (!Utils.IsPathUnderDirectory(allowedBaseDir, targetPath))
            {
                throw new InvalidDataException($"Blocked potential path traversal: {entry.FullName}");
            }
            if (IsProtectedPath(relativePath, pathComparison))
            {
                Console.WriteLine($"Skipped protected user data: {relativePath}");
                continue;
            }

            var stagedPath = Path.Combine(stagingRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
            if (!TryExtractToFile(entry, stagedPath))
            {
                throw new IOException($"Could not extract {entry.FullName}");
            }
            result.Add(new StagedFile(stagedPath, relativePath, targetPath));
        }

        if (result.Count == 0)
        {
            throw new InvalidDataException("The update archive contains nothing to install.");
        }
        return result;
    }

    /// <summary>
    /// Moves staged files into place, backing up every replaced file. Existing
    /// files under bin/ are kept (user-provided cores), as before.
    /// </summary>
    private static void ApplyStaged(List<StagedFile> staged, string backupRoot)
    {
        var pathComparison = Utils.GetPathComparison();
        var applied = new List<StagedFile>();
        Directory.CreateDirectory(backupRoot);

        try
        {
            foreach (var file in staged)
            {
                // Keep user-provided binaries in bin/ that already exist.
                if (file.RelativePath.StartsWith("bin/", pathComparison) && File.Exists(file.TargetPath))
                {
                    Console.WriteLine($"Kept existing {file.RelativePath}");
                    continue;
                }

                var backupPath = Path.Combine(backupRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(file.TargetPath) || Directory.Exists(file.TargetPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                    MoveWithRetry(file.TargetPath, backupPath, overwrite: true);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(file.TargetPath)!);
                MoveWithRetry(file.SourcePath, file.TargetPath, overwrite: false);
                applied.Add(file);
                Console.WriteLine(file.TargetPath);
            }

            // Files under bin/ that already existed are intentionally kept; they
            // remain in staging and are removed with it. Nothing else may remain.
            var notInstalled = staged.Count(file =>
                File.Exists(file.SourcePath)
                && !(file.RelativePath.StartsWith("bin/", pathComparison) && File.Exists(file.TargetPath)));
            if (notInstalled > 0)
            {
                throw new IOException("Not all staged files were installed.");
            }
        }
        catch
        {
            RollbackApplied(applied, backupRoot);
            throw;
        }
    }

    private static void RollbackApplied(List<StagedFile> applied, string backupRoot)
    {
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            var file = applied[i];
            try
            {
                if (File.Exists(file.TargetPath))
                {
                    File.Delete(file.TargetPath);
                }
                var backupPath = Path.Combine(backupRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(backupPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file.TargetPath)!);
                    File.Move(backupPath, file.TargetPath, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Rollback could not restore {file.RelativePath}: {ex.Message}");
            }
        }
        CleanupDirectory(backupRoot);
    }

    /// <summary>Restores every file from the backup directory (safety net).</summary>
    private static void Rollback(string backupRoot)
    {
        if (!Directory.Exists(backupRoot))
        {
            return;
        }
        foreach (var backupPath in Directory.EnumerateFiles(backupRoot, "*", SearchOption.AllDirectories))
        {
            try
            {
                var relative = Path.GetRelativePath(backupRoot, backupPath);
                var target = Utils.GetPath(relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(backupPath, target, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Rollback could not restore {backupPath}: {ex.Message}");
            }
        }
        CleanupDirectory(backupRoot);
    }

    private static bool IsProtectedPath(string relativePath, StringComparison comparison)
    {
        var first = relativePath.Split('/')[0];
        string[] protectedRoots = ["binconfigs", "guiconfigs", "guitemps", "guibackups"];
        if (protectedRoots.Any(root => string.Equals(root, first, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return string.Equals(relativePath, "guiNConfig.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativePath, "guiNDB.db", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractToFile(ZipArchiveEntry entry, string outputPath)
    {
        var retryCount = 5;
        var delayMs = 1000;

        for (var i = 1; i <= retryCount; i++)
        {
            try
            {
                entry.ExtractToFile(outputPath, true);
                return true;
            }
            catch
            {
                if (i < retryCount)
                {
                    Thread.Sleep(delayMs * i);
                }
            }
        }
        return false;
    }

    private static void MoveWithRetry(string source, string destination, bool overwrite)
    {
        const int attempts = 5;
        for (var i = 1; i <= attempts; i++)
        {
            try
            {
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception) when (i < attempts)
            {
                Thread.Sleep(250 * i);
            }
        }
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not remove {path}: {ex.Message}");
        }
    }

    private static void StartApp()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(TestSkipStartEnv), "1", StringComparison.Ordinal))
        {
            return;
        }
        Utils.StartV2RayN();
    }
}
