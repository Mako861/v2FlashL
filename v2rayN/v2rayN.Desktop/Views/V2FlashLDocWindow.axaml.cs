using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ServiceLib.Handler.Data;

namespace v2rayN.Desktop.Views;

/// <summary>
/// Reusable documentation window. Supports simple markup: "## " headings,
/// "# " title, "- " bullets and blank lines as paragraph separators.
/// </summary>
public partial class V2FlashLDocWindow : Window
{
    private bool _markOnboardingShown;

    public V2FlashLDocWindow()
    {
        InitializeComponent();
        btnClose.Click += (_, _) => Close();
        Closed += OnClosed;
    }

    public V2FlashLDocWindow(string title, string body, bool markOnboardingShown = false) : this()
    {
        Title = title;
        txtTitle.Text = title;
        _markOnboardingShown = markOnboardingShown;
        // This window is also the first-run intro: its action is "continue",
        // while help pages keep the neutral "close" label.
        btnClose.Content = markOnboardingShown ? "Продолжить" : "Закрыть";
        RenderBody(body);
    }

    private void RenderBody(string body)
    {
        bodyPanel.Children.Clear();
        foreach (var rawLine in body.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0)
            {
                bodyPanel.Children.Add(new Border { Height = 6 });
                continue;
            }

            if (line.StartsWith("! ", StringComparison.Ordinal))
            {
                bodyPanel.Children.Add(new Border
                {
                    Margin = new Avalonia.Thickness(0, 4, 0, 4),
                    Padding = new Avalonia.Thickness(10, 8),
                    CornerRadius = new Avalonia.CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(38, 255, 196, 0)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(170, 255, 196, 0)),
                    BorderThickness = new Avalonia.Thickness(1),
                    Child = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontWeight = FontWeight.SemiBold,
                        Text = line[2..],
                    },
                });
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                bodyPanel.Children.Add(new TextBlock
                {
                    Margin = new Avalonia.Thickness(0, 8, 0, 0),
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Text = line[3..],
                });
                continue;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal))
            {
                bodyPanel.Children.Add(new TextBlock
                {
                    Margin = new Avalonia.Thickness(12, 0, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Text = "•  " + line[2..].TrimStart(),
                });
                continue;
            }

            bodyPanel.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = line,
            });
        }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        if (!_markOnboardingShown)
        {
            return;
        }
        try
        {
            var config = ConfigTextHandler.Config;
            config.V2FlashLItem ??= new();
            config.V2FlashLItem.OnboardingShown = true;
            await ConfigTextHandler.SaveConfig();
        }
        catch
        {
            // A missing flag only means the page is shown again next time.
        }
    }
}
