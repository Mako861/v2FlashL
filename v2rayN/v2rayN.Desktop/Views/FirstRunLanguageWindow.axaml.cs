using System.Globalization;

namespace v2rayN.Desktop.Views;

public partial class FirstRunLanguageWindow : Window
{
    private bool _allowClose;
    private bool _saving;

    public FirstRunLanguageWindow()
    {
        InitializeComponent();
        cmbLanguages.ItemsSource = Global.LanguageOptions;
        cmbLanguages.SelectedIndex = 2; // English
        Closing += OnClosing;
        btnContinue.Click += BtnContinue_Click;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
        }
    }

    private async void BtnContinue_Click(object? sender, RoutedEventArgs e)
    {
        if (_saving)
        {
            return;
        }

        _saving = true;
        btnContinue.IsEnabled = false;
        txtError.Text = string.Empty;
        try
        {
            var option = cmbLanguages.SelectedItem as LanguageOption;
            var language = option?.Value ?? "en";
            var previous = ConfigTextHandler.Config.UiItem.CurrentLanguage;
            ConfigTextHandler.Config.UiItem.CurrentLanguage = language;
            if (await ConfigTextHandler.SaveConfig() != 0)
            {
                ConfigTextHandler.Config.UiItem.CurrentLanguage = previous;
                txtError.Text = "Не удалось сохранить язык. Попробуйте ещё раз.";
                return;
            }
            Thread.CurrentThread.CurrentUICulture = new CultureInfo(language);
            _allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            txtError.Text = $"Не удалось сохранить язык: {ex.GetType().Name}";
        }
        finally
        {
            _saving = false;
            btnContinue.IsEnabled = true;
        }
    }
}
