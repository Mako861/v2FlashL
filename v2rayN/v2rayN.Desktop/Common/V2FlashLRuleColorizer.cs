using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using V2FlashL.Core;

namespace v2rayN.Desktop.Common;

/// <summary>
/// AvaloniaEdit colorizer for the raw rules editor. Colours come from the
/// active theme (SemiColor* resources), never from literals, so light/dark and
/// the V2FlashL palette all stay readable.
/// </summary>
public sealed class RulesRawColorizer : DocumentColorizingTransformer
{
    private readonly IReadOnlyDictionary<UserRuleTokenKind, IBrush> _brushes;
    private readonly IBrush? _invalidBackground;
    private readonly IBrush? _danger;
    private readonly string _proxyName;

    public RulesRawColorizer(
        IReadOnlyDictionary<UserRuleTokenKind, IBrush> brushes,
        IBrush? invalidBackground,
        IBrush? danger,
        string proxyName)
    {
        _brushes = brushes;
        _invalidBackground = invalidBackground;
        _danger = danger;
        _proxyName = proxyName;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        var text = CurrentContext.Document.GetText(line);
        var trimmed = text.TrimStart();
        if (trimmed.Length == 0) return;
        var spans = UserRuleSyntax.Tokenize(text);
        var syntaxInvalid = spans.Any(span => span.Kind == UserRuleTokenKind.Invalid);

        // Lexically valid lines can still fail value validation (CIDR, port,
        // domain, regex, flag); paint them as invalid too so the error is
        // visible on the line, not only in the footer.
        if (!syntaxInvalid && trimmed[0] != '#' && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            var entry = UserRulesDocument.Parse(text, _proxyName).FirstOrDefault();
            if (entry is { Kind: UserRuleEntryKind.Rule, Error: not null })
            {
                PaintInvalid(line, 0, text.Length);
                return;
            }
        }

        foreach (var span in spans)
        {
            if (span.Length <= 0 || !_brushes.TryGetValue(span.Kind, out var brush)) continue;
            var start = line.Offset + span.Start;
            var end = start + span.Length;
            var kind = span.Kind;
            ChangeLinePart(start, end, element =>
            {
                element.TextRunProperties.SetForegroundBrush(brush);
                if (kind == UserRuleTokenKind.RuleType)
                {
                    var typeface = element.TextRunProperties.Typeface;
                    element.TextRunProperties.SetTypeface(
                        new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold));
                }
                if (kind == UserRuleTokenKind.Invalid)
                {
                    element.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
                    if (_invalidBackground is not null)
                    {
                        element.TextRunProperties.SetBackgroundBrush(_invalidBackground);
                    }
                }
            });
        }
    }

    private void PaintInvalid(DocumentLine line, int startOffset, int length)
    {
        ChangeLinePart(line.Offset + startOffset, line.Offset + startOffset + length, element =>
        {
            if (_danger is not null) element.TextRunProperties.SetForegroundBrush(_danger);
            element.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
            if (_invalidBackground is not null) element.TextRunProperties.SetBackgroundBrush(_invalidBackground);
        });
    }
}

/// <summary>Theme binding and shared layout defaults for the raw rules editor.</summary>
public static class RulesRawEditorTheme
{
    public static void Style(TextEditor editor)
    {
        editor.FontFamily = V2FlashLCodeHighlighting.CodeFontFamily;
        editor.WordWrap = false;
        editor.ShowLineNumbers = true;
        editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        editor.Options.HighlightCurrentLine = false;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.IndentationSize = 2;
        editor.Options.ConvertTabsToSpaces = true;
        editor.Options.AllowScrollBelowDocument = true;
        editor.Options.LineHeightFactor = 1.35;
    }

    public static void AttachColorizer(TextEditor editor, ThemeVariant variant)
    {
        var app = Application.Current;
        var textView = editor.TextArea?.TextView;
        if (app is null || textView is null) return;
        foreach (var old in textView.LineTransformers.OfType<RulesRawColorizer>().ToList())
        {
            textView.LineTransformers.Remove(old);
        }
        textView.LineTransformers.Add(Create(variant, app));
        textView.InvalidateVisual();
    }

    private static RulesRawColorizer Create(ThemeVariant variant, Application app)
    {
        IBrush Get(string key, IBrush fallback)
            => app.TryFindResource(key, variant, out var value) && value is IBrush brush ? brush : fallback;

        var brushes = new Dictionary<UserRuleTokenKind, IBrush>
        {
            [UserRuleTokenKind.RuleType] = Get("SemiColorText0", Brushes.White),
            [UserRuleTokenKind.Value] = Get("SemiColorText1", Brushes.LightGray),
            [UserRuleTokenKind.PolicyDirect] = Get("SemiColorSuccess", Brushes.LightGreen),
            [UserRuleTokenKind.PolicyReject] = Get("SemiColorDanger", Brushes.IndianRed),
            [UserRuleTokenKind.PolicyProxy] = Get("SemiColorInformation", Brushes.LightSkyBlue),
            [UserRuleTokenKind.Flag] = Get("SemiColorText2", Brushes.Gray),
            [UserRuleTokenKind.Comment] = Get("SemiColorText3", Brushes.Gray),
            [UserRuleTokenKind.DisabledPrefix] = Get("SemiColorWarning", Brushes.Goldenrod),
            [UserRuleTokenKind.DisabledRule] = Get("SemiColorText3", Brushes.Gray),
            [UserRuleTokenKind.Invalid] = Get("SemiColorDanger", Brushes.IndianRed),
        };
        var invalidBackground = Get("SemiColorDangerLight", Brushes.Transparent);
        var danger = Get("SemiColorDanger", Brushes.IndianRed);
        return new RulesRawColorizer(brushes, invalidBackground, danger, MihomoConfigGenerator.ProxyName);
    }
}
