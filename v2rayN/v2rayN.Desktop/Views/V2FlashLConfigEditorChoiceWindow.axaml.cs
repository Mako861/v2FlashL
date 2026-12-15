using Avalonia.Controls;
using Avalonia.Interactivity;
using ServiceLib.V2FlashL;

namespace v2rayN.Desktop.Views;

public enum V2FlashLConfigEditorChoice
{
    Cancel,
    Standard,
    UserRules,
    GlobalRules,
    ViewLoadedMihomo,
    ViewLoadedXray,
}

public partial class V2FlashLConfigEditorChoiceWindow : Window
{
    public V2FlashLConfigEditorChoiceWindow()
    {
        InitializeComponent();
        btnStandard.Click += (_, _) => Close(V2FlashLConfigEditorChoice.Standard);
        btnUserRules.Click += (_, _) => Close(V2FlashLConfigEditorChoice.UserRules);
        btnGlobalRules.Click += (_, _) => Close(V2FlashLConfigEditorChoice.GlobalRules);
        btnLoadedMihomo.Click += (_, _) => Close(V2FlashLConfigEditorChoice.ViewLoadedMihomo);
        btnLoadedXray.Click += (_, _) => Close(V2FlashLConfigEditorChoice.ViewLoadedXray);
        btnCancel.Click += (_, _) => Close(V2FlashLConfigEditorChoice.Cancel);
        var host = V2FlashLHost.Current;
        if (host.GetLoadedMihomoConfig() is null)
        {
            btnLoadedMihomo.IsEnabled = false;
            ToolTip.SetTip(btnLoadedMihomo, "Доступно при запущенном managed-профиле (TUN/VPN).");
        }
        if (host.GetLoadedXrayConfig() is null)
        {
            btnLoadedXray.IsEnabled = false;
            ToolTip.SetTip(btnLoadedXray, "Доступно при запущенном managed-профиле (TUN/VPN).");
        }
    }
}
