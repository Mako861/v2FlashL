using Avalonia.Input.Platform;

namespace v2rayN.Desktop.Common;

internal class AvaUtils
{
    public static async Task<string?> GetClipboardData(Window owner)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            if (clipboard == null)
            {
                return null;
            }

            return await clipboard.TryGetTextAsync();
        }
        catch
        {
            return null;
        }
    }

    public static async Task SetClipboardData(Visual? visual, string strData)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(visual)?.Clipboard;
            if (clipboard == null)
            {
                return;
            }

            await clipboard.SetTextAsync(strData);
        }
        catch
        {
        }
    }

    public static WindowIcon GetAppIcon(ESysProxyType sysProxyType)
    {
        var index = (int)sysProxyType + 1;
        // Always use the embedded multi-size ICO. The old code first looked
        // for a loose NotifyIconN.ico beside the exe (stale files survived
        // upgrades) and then decoded the embedded ICO into a single Bitmap,
        // which dropped all other frames and made the taskbar/tray icon blurry.
        // WindowIcon(Stream) keeps the original ICO frames; Avalonia's Win32
        // backend selects the right size for each DPI.
        var uri = new Uri(Path.Combine(Global.AvaAssets, $"NotifyIcon{index}.ico"));
        using var stream = AssetLoader.Open(uri);
        return new(stream);
    }
}
