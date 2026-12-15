using Avalonia.Interactivity;
using v2rayN.Desktop.Common;

namespace v2rayN.Desktop.Views;

/// <summary>
/// Read-only code viewer for a Mihomo YAML, adapted Xray JSON or a rules
/// preview. Used both for "what will be applied" previews and for the
/// configurations actually loaded by the running cores.
/// </summary>
public partial class V2FlashLConfigPreviewWindow : Window
{
    public V2FlashLConfigPreviewWindow()
    {
        InitializeComponent();
        btnCopy.Click += Copy_Click;
    }

    public V2FlashLConfigPreviewWindow(
        string title,
        string content,
        string? subtitle = null,
        IReadOnlyList<string>? notes = null,
        V2FlashLCodeKind kind = V2FlashLCodeKind.Plain) : this()
    {
        Title = title;
        txtTitle.Text = title;
        txtPath.Text = subtitle ?? string.Empty;
        txtPath.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
        var noteLines = notes?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => "• " + x).ToList() ?? [];
        notesList.ItemsSource = noteLines;
        notesList.IsVisible = noteLines.Count > 0;
        txtConfig.Text = content;
        V2FlashLCodeHighlighting.Configure(txtConfig, kind, readOnly: true);
    }

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        await AvaUtils.SetClipboardData(this, txtConfig.Text ?? string.Empty);
        btnCopy.Content = "Скопировано";
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
