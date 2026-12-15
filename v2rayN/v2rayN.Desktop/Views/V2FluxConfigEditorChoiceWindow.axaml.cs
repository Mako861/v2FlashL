using Avalonia.Controls;
using Avalonia.Interactivity;
using ServiceLib.V2Flux;

namespace v2rayN.Desktop.Views;

public enum V2FluxConfigEditorChoice
{
    Cancel,
    Standard,
    UserRules,
    GlobalRules,
    ViewLoadedMihomo,
    ViewLoadedXray,
}

public partial class V2FluxConfigEditorChoiceWindow : Window
{
    public V2FluxConfigEditorChoiceWindow()
    {
        InitializeComponent();
        btnStandard.Click += (_, _) => Close(V2FluxConfigEditorChoice.Standard);
        btnUserRules.Click += (_, _) => Close(V2FluxConfigEditorChoice.UserRules);
        btnGlobalRules.Click += (_, _) => Close(V2FluxConfigEditorChoice.GlobalRules);
        btnLoadedMihomo.Click += (_, _) => Close(V2FluxConfigEditorChoice.ViewLoadedMihomo);
        btnLoadedXray.Click += (_, _) => Close(V2FluxConfigEditorChoice.ViewLoadedXray);
        btnCancel.Click += (_, _) => Close(V2FluxConfigEditorChoice.Cancel);
        UpdateLoadedButtons();
        Activated += (_, _) => UpdateLoadedButtons();
    }

    private void UpdateLoadedButtons()
    {
        var host = V2FluxHost.Current;
        var mihomo = host.GetLoadedMihomoConfig() is not null;
        var xray = host.GetLoadedXrayConfig() is not null;
        btnLoadedMihomo.IsEnabled = mihomo;
        btnLoadedXray.IsEnabled = xray;
        if (!mihomo) ToolTip.SetTip(btnLoadedMihomo, "Доступно при запущенном managed-профиле (TUN/VPN).");
        if (!xray) ToolTip.SetTip(btnLoadedXray, "Доступно при запущенном managed-профиле (TUN/VPN).");
    }
}
