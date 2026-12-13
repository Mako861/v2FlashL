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
