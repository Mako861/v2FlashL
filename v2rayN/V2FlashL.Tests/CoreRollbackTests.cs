using ServiceLib.Manager;

namespace V2FlashL.Tests;

public class CoreRollbackTests
{
    [Test]
    public async Task FailedStartRestoresPreviousConfigAndRemovesBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "v2fl-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.json");
        var candidate = Path.Combine(dir, "config.candidate.json");
        try
        {
            await File.WriteAllTextAsync(target, "old");
            await File.WriteAllTextAsync(candidate, "new");

            var rollback = new CoreManager.ConfigRollback(target);
            rollback.InstallCandidate(candidate);
            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("new");

            rollback.Finish(started: false);

            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("old");
            await Assert.That(Directory.GetFiles(dir, "*.v2fl-rollback")).IsEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task SuccessfulStartKeepsCandidateAndRemovesBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "v2fl-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.json");
        var candidate = Path.Combine(dir, "config.candidate.json");
        try
        {
            await File.WriteAllTextAsync(target, "old");
            await File.WriteAllTextAsync(candidate, "new");

            var rollback = new CoreManager.ConfigRollback(target);
            rollback.InstallCandidate(candidate);
            rollback.Finish(started: true);

            await Assert.That(await File.ReadAllTextAsync(target)).IsEqualTo("new");
            await Assert.That(Directory.GetFiles(dir, "*.v2fl-rollback")).IsEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task FailedStartWithoutPreviousConfigRemovesInstalledConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "v2fl-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.json");
        var candidate = Path.Combine(dir, "config.candidate.json");
        try
        {
            await File.WriteAllTextAsync(candidate, "new");

            var rollback = new CoreManager.ConfigRollback(target);
            rollback.InstallCandidate(candidate);
            rollback.Finish(started: false);

            await Assert.That(File.Exists(target)).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
