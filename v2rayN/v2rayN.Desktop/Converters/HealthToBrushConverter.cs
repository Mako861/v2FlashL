using System.Globalization;
using Avalonia.Data.Converters;

namespace v2rayN.Desktop.Converters;

/// <summary>Maps the legacy health status to a semantic indicator selection.</summary>
public sealed class HealthToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string ?? string.Empty;
        var kind = text.StartsWith("⛔", StringComparison.Ordinal) ? "error"
            : text.StartsWith("⚠", StringComparison.Ordinal) ? "warning"
            : text.StartsWith("✅", StringComparison.Ordinal) ? "success"
            : "info";
        return string.Equals(kind, parameter as string, StringComparison.Ordinal);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
