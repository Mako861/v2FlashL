using Avalonia.Input;
using Avalonia.Media;
using ServiceLib.V2FlashL;
using System.Globalization;
using v2rayN.Desktop.Common;

namespace v2rayN.Desktop.Views;

// The first-run window hosts all setup pages, while the separate help windows remain reusable.
public partial class FirstRunLanguageWindow : Window
{
    private int _step;
    private bool _saving;
    public bool Completed { get; private set; }

    public FirstRunLanguageWindow()
    {
        InitializeComponent();
        var config = ConfigTextHandler.Config;
        config.V2FlashLItem ??= new();
        _step = config.UiItem.CurrentLanguage.IsNullOrEmpty() ? 0
            : config.V2FlashLItem.HardKillSwitchIntroShown != true ? 1 : 2;
        cmbLanguages.ItemsSource = Global.LanguageOptions;
        cmbLanguages.SelectedItem = Global.LanguageOptions.FirstOrDefault(x => x.Value == config.UiItem.CurrentLanguage)
            ?? Global.LanguageOptions[2];
        chkEnableHard.IsChecked = V2FlashLSetupDefaults.InitialHardKillSwitch(
            config.V2FlashLItem.HardKillSwitchIntroShown == true, config.V2FlashLItem.KillSwitchHard);
        RenderDocumentation();
        ShowStep();
        Closing += (_, e) => { if (_saving) e.Cancel = true; };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        btnBack.Click += (_, _) => { if (!_saving && _step > 0) { _step--; ShowStep(); } };
        btnContinue.Click += ContinueClick;
    }

    private void RenderDocumentation()
    {
        V2FlashLDocRenderer.Render(docPage, V2FlashLDocs.SubscriptionBody);
    }

    private void ShowStep()
    {
        languagePage.IsVisible = _step == 0;
        killPage.IsVisible = _step == 1;
        hardChoicePanel.IsVisible = _step == 1;
        docPage.IsVisible = _step == 2;
        txtStep.Text = $"Шаг {_step + 1} из 3";
        txtTitle.Text = _step switch { 0 => "Язык / Language", 1 => "Hard Kill Switch", _ => V2FlashLDocs.SubscriptionTitle };
        btnBack.IsVisible = _step > 0;
        btnContinue.Content = _step == 2 ? "Начать" : "Продолжить";
        txtError.Text = string.Empty;
        scroll.Offset = default;
    }

    private async void ContinueClick(object? sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _saving = true;
        btnContinue.IsEnabled = btnBack.IsEnabled = false;
        txtError.Text = string.Empty;
        var config = ConfigTextHandler.Config;
        var oldLanguage = config.UiItem.CurrentLanguage;
        var oldHard = config.V2FlashLItem.KillSwitchHard;
        var oldIntro = config.V2FlashLItem.HardKillSwitchIntroShown;
        var oldOnboarding = config.V2FlashLItem.OnboardingShown;
        var saved = false;
        try
        {
            if (_step == 0)
            {
                var option = cmbLanguages.SelectedItem as LanguageOption;
                if (option == null) { txtError.Text = "Выберите язык / Choose a language."; return; }
                config.UiItem.CurrentLanguage = option.Value;
            }
            else if (_step == 1)
            {
                config.V2FlashLItem.KillSwitchHard = chkEnableHard.IsChecked == true;
                config.V2FlashLItem.HardKillSwitchIntroShown = true;
            }
            else config.V2FlashLItem.OnboardingShown = true;

            if (await ConfigTextHandler.SaveConfig() != 0)
            {
                txtError.Text = "Не удалось сохранить настройки. Попробуйте ещё раз. / Could not save settings. Please retry.";
                return;
            }
            saved = true;
            if (_step == 0)
            {
                Thread.CurrentThread.CurrentUICulture = new CultureInfo(config.UiItem.CurrentLanguage);
                (Application.Current as App)?.RefreshTrayMenu();
            }
            if (_step == 1 && chkEnableHard.IsChecked != true && V2FlashLHost.Current.IsHardKillSwitchArmed)
                await V2FlashLHost.Current.DisarmHardKillSwitchAsync();
            if (_step == 2) { Completed = true; _saving = false; Close(); }
            else { _step++; ShowStep(); }
        }
        catch (Exception ex)
        {
            txtError.Text = $"Не удалось завершить шаг: {ex.GetType().Name}. Попробуйте ещё раз.";
        }
        finally
        {
            if (!saved)
            {
                config.UiItem.CurrentLanguage = oldLanguage;
                config.V2FlashLItem.KillSwitchHard = oldHard;
                config.V2FlashLItem.HardKillSwitchIntroShown = oldIntro;
                config.V2FlashLItem.OnboardingShown = oldOnboarding;
            }
            _saving = false;
            btnContinue.IsEnabled = btnBack.IsEnabled = true;
        }
    }
}
