using ServiceLib;
using ServiceLib.Handler.Data;
using ServiceLib.Manager;
using ServiceLib.V2FlashL;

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
            await new V2FlashLDocWindow(Common.V2FlashLDocs.KillSwitchTitle, Common.V2FlashLDocs.KillSwitchBody).ShowDialog(this);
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
            config.V2FlashLItem ??= new();
            config.V2FlashLItem.KillSwitchHard = enable;
            config.V2FlashLItem.HardKillSwitchIntroShown = true;
            await ConfigTextHandler.SaveConfig();
            if (!enable && V2FlashLHost.Current.IsHardKillSwitchArmed)
            {
                await V2FlashLHost.Current.DisarmHardKillSwitchAsync();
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
