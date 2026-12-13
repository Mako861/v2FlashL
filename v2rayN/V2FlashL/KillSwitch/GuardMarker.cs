using ServiceLib.Common;

namespace V2FlashL.KillSwitch;

/// <summary>
/// Marker file that survives a crash and tells the next start that OS rules may
/// be left behind. Contains only a timestamp, never secrets.
/// </summary>
internal static class GuardMarker
{
    private const string FileName = "v2flashl-killswitch.armed";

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
        try { return File.Exists(MarkerPath); } catch { return false; }
    }

    public static void Delete()
    {
        try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); } catch { }
    }
}
