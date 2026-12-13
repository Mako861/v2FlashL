using Avalonia.Controls;
using Avalonia.Interactivity;

namespace v2rayN.Desktop.Views;

public enum V2FlashLConfigEditorChoice
{
    Cancel,
    Standard,
    UserRules,
    GlobalRules,
}

public partial class V2FlashLConfigEditorChoiceWindow : Window
{
    public V2FlashLConfigEditorChoiceWindow()
    {
        InitializeComponent();
        btnStandard.Click += (_, _) => Close(V2FlashLConfigEditorChoice.Standard);
        btnUserRules.Click += (_, _) => Close(V2FlashLConfigEditorChoice.UserRules);
        btnGlobalRules.Click += (_, _) => Close(V2FlashLConfigEditorChoice.GlobalRules);
        btnCancel.Click += (_, _) => Close(V2FlashLConfigEditorChoice.Cancel);
    }
}
