using ServiceLib;
using ServiceLib.Handler.Data;
using ServiceLib.Manager;
using ServiceLib.V2Flux;

namespace v2rayN.Desktop.Views;

public partial class HardKillSwitchIntroWindow : Window
{
    private bool _saving;

    public HardKillSwitchIntroWindow()
    {
        InitializeComponent();
        btnContinue.Click += async (_, _) => await SaveAsync(chkEnableHard.IsChecked == true);
        btnLater.Click += async (_, _) => await SaveAsync(false);
        btnKillSwitchHelp.Click += async (_, _) =>
            await new V2FluxDocWindow(Common.V2FluxDocs.KillSwitchTitle, Common.V2FluxDocs.KillSwitchBody).ShowDialog(this);
    }

    private async Task SaveAsync(bool enable)
    {
        if (_saving)
        {
            return;
        }
        _saving = true;
        btnContinue.IsEnabled = false;
        btnLater.IsEnabled = false;
        try
        {
            var config = ConfigTextHandler.Config;
            config.V2FluxItem ??= new();
            config.V2FluxItem.KillSwitchHard = enable;
            config.V2FluxItem.HardKillSwitchIntroShown = true;
            await ConfigTextHandler.SaveConfig();
            if (!enable && V2FluxHost.Current.IsHardKillSwitchArmed)
            {
                await V2FluxHost.Current.DisarmHardKillSwitchAsync();
            }
        }
        catch (Exception ex)
        {
            NoticeManager.Instance.SendMessageEx($"Не удалось сохранить настройку Kill Switch: {ex.GetType().Name}. Будет использован soft-режим.");
        }
        finally
        {
            _saving = false;
            Close();
        }
    }
}
