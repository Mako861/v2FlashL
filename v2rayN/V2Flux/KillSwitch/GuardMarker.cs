using ServiceLib.Common;

namespace V2Flux.KillSwitch;

/// <summary>
/// Marker file that survives a crash and tells the next start that OS rules may
/// be left behind. Contains only a timestamp, never secrets.
/// </summary>
internal static class GuardMarker
{
    private const string FileName = "v2flux-killswitch.armed";

    public static string MarkerPath => Utils.GetBinConfigPath(FileName);

    public static void Write()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, DateTime.UtcNow.ToString("O"));
        }
        catch
        {
            // A missing marker is not fatal: Windows uses a dynamic WFP session.
        }
    }

    public static bool Exists()
    {
        try
        {
            if (File.Exists(MarkerPath)) return true;
            var dir = System.IO.Path.GetDirectoryName(MarkerPath);
            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir)
                && Directory.EnumerateFiles(dir, "*-killswitch.armed").Any();
        }
        catch { return false; }
    }

    public static void Delete()
    {
        try
        {
            if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
            var dir = System.IO.Path.GetDirectoryName(MarkerPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                foreach (var marker in Directory.EnumerateFiles(dir, "*-killswitch.armed"))
                {
                    try { File.Delete(marker); } catch { }
                }
            }
        }
        catch { }
    }
}
