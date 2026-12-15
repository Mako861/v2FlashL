using Avalonia.Media;
using ServiceLib.Enums;
using ServiceLib.V2Flux;

namespace v2rayN.Desktop.Common;

/// <summary>
/// Muted dark violet / antique gold / porcelain palette for v2Flux.
/// The custom variant inherits Semi dark resources for tokens not overridden here.
/// </summary>
public static class V2FluxTheme
{
    private static readonly ThemeVariant Variant = new(nameof(ETheme.V2Flux), ThemeVariant.Dark);

    public static bool IsSelected(string? theme)
        => string.Equals(ThemeMigration.Normalize(theme), nameof(ETheme.V2Flux), StringComparison.Ordinal);

    public static void Apply(string? theme)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        // Config load already normalizes stored themes; this keeps an unknown or
        // stale runtime value on the custom variant instead of the system default.
        var normalized = ThemeMigration.Normalize(theme);
        if (IsSelected(normalized))
        {
            if (!app.Resources.ThemeDictionaries.ContainsKey(Variant))
            {
                app.Resources.ThemeDictionaries[Variant] = BuildPalette();
            }
            app.RequestedThemeVariant = Variant;
            return;
        }

        app.RequestedThemeVariant = normalized switch
        {
            nameof(ETheme.Dark) => ThemeVariant.Dark,
            nameof(ETheme.Aquatic) => Semi.Avalonia.SemiTheme.Aquatic,
            nameof(ETheme.Desert) => Semi.Avalonia.SemiTheme.Desert,
            nameof(ETheme.Dusk) => Semi.Avalonia.SemiTheme.Dusk,
            nameof(ETheme.NightSky) => Semi.Avalonia.SemiTheme.NightSky,
            nameof(ETheme.Light) => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
    }

    private static ResourceDictionary BuildPalette()
    {
        var d = new ResourceDictionary();
        void Brush(string key, string hex) => d[key] = new SolidColorBrush(Color.Parse(hex));

        // Violet primary, deliberately muted, not neon.
        Brush("SemiColorPrimary", "#7A63B5");
        Brush("SemiColorPrimaryPointerover", "#6E58A8");
        Brush("SemiColorPrimaryActive", "#5A478C");
        Brush("SemiColorPrimaryDisabled", "#4A3E5E");
        Brush("SemiColorPrimaryLight", "#2B233A");
        Brush("SemiColorPrimaryLightPointerover", "#342A45");
        Brush("SemiColorPrimaryLightActive", "#3D3050");

        // Antique gold secondary.
        Brush("SemiColorSecondary", "#C9A65B");
        Brush("SemiColorSecondaryPointerover", "#D4B064");
        Brush("SemiColorSecondaryActive", "#B08F4A");
        Brush("SemiColorSecondaryDisabled", "#4D4330");
        Brush("SemiColorSecondaryLight", "#2E2833");
        Brush("SemiColorSecondaryLightPointerover", "#38313A");
        Brush("SemiColorSecondaryLightActive", "#413840");

        // Dusty rose tertiary.
        Brush("SemiColorTertiary", "#C97F9A");
        Brush("SemiColorTertiaryPointerover", "#D995B0");
        Brush("SemiColorTertiaryActive", "#B8708A");
        Brush("SemiColorTertiaryLight", "#33242C");
        Brush("SemiColorTertiaryLightPointerover", "#3D2A34");
        Brush("SemiColorTertiaryLightActive", "#472F3B");

        // Deep plum surfaces.
        Brush("SemiColorBackground0", "#17141F");
        Brush("SemiColorBackground1", "#1D1927");
        Brush("SemiColorBackground2", "#252030");
        Brush("SemiColorBackground3", "#2E283A");
        Brush("SemiColorBackground4", "#3A3348");
        Brush("SemiColorFill0", "#1E1A28");
        Brush("SemiColorFill1", "#282232");
        Brush("SemiColorFill2", "#332C40");
        Brush("SemiColorWindow", "#17141F");
        Brush("SemiColorWindowText", "#F5F1FA");
        Brush("SemiColorButtonFace", "#2A2434");
        Brush("SemiColorButtonText", "#F5F1FA");
        Brush("SemiColorNavBackground", "#1C1825");
        Brush("SemiColorOverlayBackground", "#17141F");

        // Warm porcelain text on dark.
        Brush("SemiColorText0", "#F5F1FA");
        Brush("SemiColorText1", "#D9D1E4");
        Brush("SemiColorText2", "#B7ACC8");
        Brush("SemiColorText3", "#8F849F");
        Brush("SemiColorGrayText", "#A79CB8");
        Brush("SemiColorBorder", "#3B3448");
        Brush("SemiColorFocusBorder", "#B9A5E6");
        Brush("SemiColorDisabledBackground", "#241F2E");
        Brush("SemiColorDisabledBorder", "#352E42");
        Brush("SemiColorDisabledFill", "#282232");
        Brush("SemiColorDisabledText", "#8F849F");
        Brush("SemiColorBlack", "#0F0D14");
        Brush("SemiColorWhite", "#F5F1FA");

        Brush("SemiColorDanger", "#D8788E");
        Brush("SemiColorDangerPointerover", "#E08A9E");
        Brush("SemiColorDangerActive", "#C56A7E");
        Brush("SemiColorDangerLight", "#38232A");
        Brush("SemiColorDangerLightPointerover", "#432A33");
        Brush("SemiColorDangerLightActive", "#4D303A");

        Brush("SemiColorSuccess", "#7FB79A");
        Brush("SemiColorSuccessPointerover", "#8FC5A8");
        Brush("SemiColorSuccessActive", "#6FA68B");
        Brush("SemiColorSuccessLight", "#20312A");
        Brush("SemiColorSuccessLightPointerover", "#283C33");
        Brush("SemiColorSuccessLightActive", "#30473C");

        Brush("SemiColorWarning", "#C9A65B");
        Brush("SemiColorWarningPointerover", "#D4B064");
        Brush("SemiColorWarningLight", "#2E2833");
        Brush("SemiColorWarningLightPointerover", "#38313A");
        Brush("SemiColorWarningLightActive", "#413840");

        Brush("SemiColorInformation", "#8FA3D6");
        Brush("SemiColorInformationPointerover", "#A0B3E0");
        Brush("SemiColorInformationActive", "#7A8FC4");
        Brush("SemiColorInformationLight", "#222838");
        Brush("SemiColorInformationLightPointerover", "#2B3245");
        Brush("SemiColorInformationLightActive", "#343D52");

        Brush("SemiColorLink", "#B9A5E6");
        Brush("SemiColorLinkPointerover", "#CBB9F2");
        Brush("SemiColorLinkActive", "#A78BDB");
        Brush("SemiColorLinkVisited", "#C3A6D8");
        Brush("SemiColorHighlight", "#7A63B5");
        Brush("SemiColorHighlightBackground", "#2B233A");
        Brush("SemiColorHighlightText", "#F5F1FA");
        Brush("SemiColorHotlight", "#B9A5E6");

        // Semi DataGrid's Dark dictionary resolves its SemiColor aliases with
        // StaticResource, before this variant's palette is applied. Override the
        // actual DataGrid keys so its DynamicResource lookups follow this variant.
        d["DataGridLineBrush"] = d["SemiColorBorder"];
        d["DataGridBackground"] = d["SemiColorBackground1"];
        d["DataGridCellFocusBorderBrush"] = d["SemiColorFocusBorder"];
        d["DataGridCellCurrentBorderBrush"] = d["SemiColorBorder"];
        d["DataGridCellErrorBrush"] = d["SemiColorDangerLight"];
        d["DataGridColumnHeaderForeground"] = d["SemiColorSecondary"];
        d["DataGridColumnHeaderBackground"] = d["SemiColorBackground2"];
        d["DataGridColumnHeaderPointeroverBackground"] = d["SemiColorBackground3"];
        d["DataGridColumnHeaderPressedBackground"] = d["SemiColorBackground4"];
        d["DataGridRowErrorBackground"] = d["SemiColorDangerLight"];
        d["DataGridRowPointeroverBackground"] = d["SemiColorFill2"];
        d["DataGridRowSelectedBackground"] = d["SemiColorPrimaryLightPointerover"];
        d["DataGridRowSelectedPointeroverBackground"] = d["SemiColorPrimaryLightActive"];
        d["DataGridRowGroupHeaderExpandIconForeground"] = d["SemiColorText2"];
        d["DataGridRowGroupHeaderBackground"] = d["SemiColorFill0"];
        d["DataGridRowGroupHeaderCurrentBorderBrush"] = d["SemiColorBorder"];
        d["DataGridDisabledBackground"] = d["SemiColorDisabledFill"];
        d["DataGridScrollBarsSeparatorBackground"] = d["SemiColorFill0"];
        d["DataGridDropLocationIndicatorBackground"] = d["SemiColorPrimary"];
        return d;
    }
}
