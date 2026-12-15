using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace v2rayN.Desktop.Common;

/// <summary>
/// Renders the lightweight documentation markup used by V2FlashLDocs into
/// readable Avalonia controls: "## " headings, "- " bullets with hanging
/// indentation, "! " warning cards, numbered steps and paragraphs with a
/// comfortable line height. Shared by the help window and the first-run wizard
/// so both look the same and reserve space for the scrollbar.
/// </summary>
public static class V2FlashLDocRenderer
{
    private static readonly IBrush WarningBackground = new SolidColorBrush(Color.FromArgb(34, 255, 196, 0));
    private static readonly IBrush WarningBorder = new SolidColorBrush(Color.FromArgb(150, 255, 196, 0));
    private static readonly Regex NumberedStep = new(@"^\d+\.\s", RegexOptions.Compiled);

    public static void Render(Panel panel, string body)
    {
        panel.Children.Clear();
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                panel.Children.Add(new Border { Height = 6 });
                continue;
            }

            if (line.StartsWith("! ", StringComparison.Ordinal))
            {
                panel.Children.Add(new Border
                {
                    Margin = new Thickness(0, 6, 0, 6),
                    Padding = new Thickness(12, 9),
                    CornerRadius = new CornerRadius(8),
                    Background = WarningBackground,
                    BorderBrush = WarningBorder,
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        FontSize = 14.5,
                        LineHeight = 22,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                        Text = line[2..],
                    },
                });
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                panel.Children.Add(new TextBlock
                {
                    Margin = new Thickness(0, 14, 0, 2),
                    FontSize = 19,
                    FontWeight = FontWeight.SemiBold,
                    LineHeight = 25,
                    TextWrapping = TextWrapping.Wrap,
                    Text = line[3..],
                });
                continue;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal))
            {
                var grid = new Grid
                {
                    Margin = new Thickness(2, 1, 0, 1),
                    ColumnDefinitions = new ColumnDefinitions("18,*"),
                };
                var marker = new TextBlock
                {
                    FontSize = 15,
                    LineHeight = 23,
                    Text = "•",
                };
                var text = new TextBlock
                {
                    FontSize = 15,
                    LineHeight = 23,
                    TextWrapping = TextWrapping.Wrap,
                    Text = line[2..].TrimStart(),
                };
                Grid.SetColumn(marker, 0);
                Grid.SetColumn(text, 1);
                grid.Children.Add(marker);
                grid.Children.Add(text);
                panel.Children.Add(grid);
                continue;
            }

            var isStep = NumberedStep.IsMatch(line);
            panel.Children.Add(new TextBlock
            {
                Margin = new Thickness(isStep ? 2 : 0, 2, 0, 2),
                FontSize = 15,
                LineHeight = 23,
                TextWrapping = TextWrapping.Wrap,
                Text = line,
            });
        }
    }
}
