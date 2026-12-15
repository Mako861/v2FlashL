using ServiceLib.Enums;

namespace ServiceLib.V2Flux;

/// <summary>
/// Normalizes a persisted theme name against the current <see cref="ETheme"/>
/// members. The custom theme was renamed together with the 8.0.5.12 rebrand, so
/// user configs may still carry a value from an older release. Any non-empty
/// value that does not name a current theme is mapped to the current custom
/// theme; empty values and known names are kept (known names case-insensitively
/// canonicalized).
/// </summary>
public static class ThemeMigration
{
    private static readonly string[] ThemeNames = Enum.GetNames<ETheme>();

    public static string? Normalize(string? theme)
    {
        if (string.IsNullOrEmpty(theme))
        {
            return theme;
        }

        foreach (var name in ThemeNames)
        {
            if (name.Equals(theme, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return nameof(ETheme.V2Flux);
    }
}
