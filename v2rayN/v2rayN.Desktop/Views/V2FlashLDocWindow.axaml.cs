using Avalonia.Controls;
using ServiceLib.Handler.Data;
using v2rayN.Desktop.Common;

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
        V2FlashLDocRenderer.Render(bodyPanel, body);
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
