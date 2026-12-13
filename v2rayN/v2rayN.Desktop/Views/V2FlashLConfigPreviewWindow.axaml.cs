namespace v2rayN.Desktop.Views;

public partial class V2FlashLConfigPreviewWindow : Window
{
    public V2FlashLConfigPreviewWindow()
    {
        InitializeComponent();
    }

    public V2FlashLConfigPreviewWindow(string path, string content) : this()
    {
        txtPath.Text = path;
        txtConfig.Text = content;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
