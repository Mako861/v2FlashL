using System.Xml;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;

namespace v2rayN.Desktop.Common;

public enum V2FluxCodeKind
{
    Plain,
    Yaml,
    Json
}

/// <summary>
/// Code-editor look for the v2Flux rules raw editor and the config viewers.
/// Uses AvaloniaEdit's own highlighting engine; colours follow the muted
/// violet/gold/porcelain V2Flux palette in dark themes and a readable
/// high-contrast set in light themes.
/// </summary>
public static class V2FluxCodeHighlighting
{
    /// <summary>
    /// Cross-platform monospace fallback chain (Windows, macOS, Linux) with a
    /// generic family last; do not pin the editor to Consolas only.
    /// </summary>
    public static readonly FontFamily CodeFontFamily =
        new("Cascadia Mono, Cascadia Code, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, monospace");

    private static readonly Lazy<IHighlightingDefinition> DarkYaml = new(() => BuildYaml(dark: true));
    private static readonly Lazy<IHighlightingDefinition> LightYaml = new(() => BuildYaml(dark: false));
    private static readonly Lazy<IHighlightingDefinition> DarkJson = new(() => BuildJson(dark: true));
    private static readonly Lazy<IHighlightingDefinition> LightJson = new(() => BuildJson(dark: false));

    public static bool IsDark
        => Application.Current?.ActualThemeVariant != ThemeVariant.Light;

    public static IHighlightingDefinition? Get(V2FluxCodeKind kind, bool? dark = null)
    {
        var useDark = dark ?? IsDark;
        return kind switch
        {
            V2FluxCodeKind.Yaml => useDark ? DarkYaml.Value : LightYaml.Value,
            V2FluxCodeKind.Json => useDark ? DarkJson.Value : LightJson.Value,
            _ => null
        };
    }

    /// <summary>Applies the shared editor defaults; call after InitializeComponent.</summary>
    public static void Configure(TextEditor editor, V2FluxCodeKind kind, bool readOnly = false)
    {
        editor.FontFamily = CodeFontFamily;
        editor.ShowLineNumbers = true;
        editor.WordWrap = false;
        editor.IsReadOnly = readOnly;
        editor.Options.EnableHyperlinks = false;
        editor.Options.AllowScrollBelowDocument = false;
        editor.Options.ConvertTabsToSpaces = true;
        editor.Options.IndentationSize = 4;
        editor.SyntaxHighlighting = Get(kind);
    }

    private static IHighlightingDefinition BuildYaml(bool dark)
    {
        var c = Palette(dark);
        return Load($"""
            <?xml version="1.0"?>
            <SyntaxDefinition name="YAML" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="{c.Comment}" fontStyle="italic" />
              <Color name="Key" foreground="{c.Key}" />
              <Color name="String" foreground="{c.String}" />
              <Color name="Number" foreground="{c.Number}" />
              <Color name="Keyword" foreground="{c.Keyword}" />
              <Color name="RuleKeyword" foreground="{c.Type}" />
              <RuleSet>
                <Rule color="String">'(?:''|[^'\r\n])*'</Rule>
                <Rule color="String">"(?:\\[^\r\n]|[^"\\\r\n])*"</Rule>
                <Rule color="Key">(?:\A|(?&lt;=\n))[ \t]*(?:-[ \t]+)?[A-Za-z0-9_.\-]+(?=[ \t]*:)</Rule>
                <Rule color="Number">\b-?\d+(?:\.\d+)?\b</Rule>
                <Keywords color="Keyword">
                  <Word>true</Word>
                  <Word>false</Word>
                  <Word>null</Word>
                </Keywords>
                <Rule color="Comment">[#][^\r\n]*</Rule>
              </RuleSet>
            </SyntaxDefinition>
            """);
    }

    private static IHighlightingDefinition BuildJson(bool dark)
    {
        var c = Palette(dark);
        return Load($"""
            <?xml version="1.0"?>
            <SyntaxDefinition name="JSON" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Key" foreground="{c.Key}" />
              <Color name="String" foreground="{c.String}" />
              <Color name="Number" foreground="{c.Number}" />
              <Color name="Keyword" foreground="{c.Keyword}" fontWeight="bold" />
              <RuleSet>
                <Rule color="Key">"([^"\\]|\\.)*"(?=\s*:)</Rule>
                <Rule color="String">"([^"\\]|\\.)*"</Rule>
                <Rule color="Number">-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?</Rule>
                <Keywords color="Keyword">
                  <Word>true</Word>
                  <Word>false</Word>
                  <Word>null</Word>
                </Keywords>
              </RuleSet>
            </SyntaxDefinition>
            """);
    }

    private static IHighlightingDefinition Load(string xshd)
    {
        using var reader = XmlReader.Create(new StringReader(xshd));
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        ValidateRules(definition);
        return definition;
    }

    /// <summary>
    /// AvaloniaEdit compiles XSHD regexes with IgnorePatternWhitespace, where a
    /// leading '#' starts a regex comment and turns a rule into an empty match
    /// (AvaloniaEdit then throws during layout). Reject such definitions while
    /// loading so the preview falls back to plain text instead of failing.
    /// </summary>
    private static void ValidateRules(IHighlightingDefinition definition)
    {
        var rules = definition.MainRuleSet?.Rules;
        if (rules is null) return;
        foreach (var rule in rules)
        {
            if (rule.Regex.IsMatch(string.Empty))
            {
                throw new InvalidOperationException(
                    $"Highlighting rule in '{definition.Name}' matches an empty string: {rule.Regex}");
            }
        }
    }

    private readonly record struct CodePalette(
        string Comment, string Key, string String, string Number, string Keyword,
        string Type, string Direct, string Reject, string Proxy, string Flag);

    private static CodePalette Palette(bool dark) => dark
        ? new("#8F849F", "#B9A5E6", "#C9A65B", "#8FA3D6", "#C97F9A", "#C9A65B", "#7FB79A", "#D8788E", "#B9A5E6", "#8FA3D6")
        : new("#6E7781", "#6639BA", "#0A3069", "#0550AE", "#CF222E", "#953800", "#116329", "#CF222E", "#6639BA", "#0550AE");
}
