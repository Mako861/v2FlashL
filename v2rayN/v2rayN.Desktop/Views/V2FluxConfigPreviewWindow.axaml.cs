using Avalonia.Interactivity;
using ServiceLib.Common;
using v2rayN.Desktop.Common;

namespace v2rayN.Desktop.Views;

/// <summary>
/// Read-only code viewer for a Mihomo YAML, adapted Xray JSON or a rules
/// preview. Used both for "what will be applied" previews and for the
/// configurations actually loaded by the running cores.
/// </summary>
public partial class V2FluxConfigPreviewWindow : Window
{
    public V2FluxConfigPreviewWindow()
    {
        InitializeComponent();
        btnCopy.Click += Copy_Click;
    }

    public V2FluxConfigPreviewWindow(
        string title,
        string content,
        string? subtitle = null,
        IReadOnlyList<string>? notes = null,
        V2FluxCodeKind kind = V2FluxCodeKind.Plain) : this()
    {
        Title = title;
        txtTitle.Text = title;
        txtPath.Text = subtitle ?? string.Empty;
        txtPath.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
        var noteLines = notes?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => "• " + x).ToList() ?? [];
        notesList.ItemsSource = noteLines;
        notesList.IsVisible = noteLines.Count > 0;
        txtConfig.Text = content;
        try
        {
            V2FluxCodeHighlighting.Configure(txtConfig, kind, readOnly: true);
        }
        catch (Exception ex)
        {
            // The config must remain viewable even if a highlighting definition
            // fails at runtime on a particular OS/AvaloniaEdit build.
            Logging.SaveLog("V2FluxConfigPreviewWindow.Highlighting", ex);
            txtConfig.IsReadOnly = true;
            txtConfig.ShowLineNumbers = true;
            txtConfig.FontFamily = V2FluxCodeHighlighting.CodeFontFamily;
        }
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        await AvaUtils.SetClipboardData(this, txtConfig.Text ?? string.Empty);
        btnCopy.Content = "Скопировано";
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
