using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace v2rayN.Desktop.Converters;

/// <summary>
/// Colors the client-health banner by the leading status emoji so the most
/// important state is visible at a glance (top of the main window).
/// </summary>
public sealed class HealthToBrushConverter : IValueConverter
{
    // Muted accents for the slim state stripe; the banner background itself
    // uses the regular Semi card surface so it blends with the app theme.
    private static readonly IBrush Ok = new SolidColorBrush(Color.Parse("#4E8A6B"));
    private static readonly IBrush Info = new SolidColorBrush(Color.Parse("#56779E"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#B08B45"));
    private static readonly IBrush Error = new SolidColorBrush(Color.Parse("#B05858"));
    private static readonly IBrush Neutral = new SolidColorBrush(Color.Parse("#71757C"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string ?? string.Empty;
        if (text.StartsWith("⛔", StringComparison.Ordinal)) return Error;
        if (text.StartsWith("⚠", StringComparison.Ordinal)) return Warn;
        if (text.StartsWith("✅", StringComparison.Ordinal)) return Ok;
        if (text.StartsWith("ℹ", StringComparison.Ordinal)) return Info;
        return Neutral;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
