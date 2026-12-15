namespace ServiceLib.Tests.Common;

[NotInParallel]
public class UpdaterBootstrapTests
{
    [Test]
    public async Task NextUpdaterIsPromotedToCanonicalName()
    {
        var dir = Utils.GetBaseDirectory();
        var next = Path.Combine(dir, Utils.GetExeName("AmazTool.next"));
        var canonical = Path.Combine(dir, Utils.GetExeName("AmazTool"));
        var backup = canonical + ".test-backup";
        var hadCanonical = File.Exists(canonical);
        if (hadCanonical)
        {
            File.Move(canonical, backup, overwrite: true);
        }
        try
        {
            // PromoteUpdater validates the platform executable header before
            // replacing the canonical updater.
            var header = OperatingSystem.IsWindows()
                ? new byte[] { (byte)'M', (byte)'Z', 0, 0 }
                : new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' };
            await File.WriteAllBytesAsync(next, header.Concat(new byte[64]).ToArray());
            var exists = Utils.UpgradeAppExists(out var upgradeFileName);

            await exists.Should().BeTrue();
            await upgradeFileName.Should().BeEqualTo(canonical);
            await File.Exists(next).Should().BeFalse();
            await File.Exists(canonical).Should().BeTrue();
        }
        finally
        {
            File.Delete(next);
            File.Delete(canonical);
            if (hadCanonical && File.Exists(backup))
            {
                File.Move(backup, canonical, overwrite: true);
            }
        }
    }
}
