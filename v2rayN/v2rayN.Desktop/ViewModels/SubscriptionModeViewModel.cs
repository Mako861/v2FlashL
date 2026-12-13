using ServiceLib.V2FlashL;

namespace v2rayN.Desktop.ViewModels;

public class SubscriptionModeViewModel : MyReactiveObject
{
    private SubscriptionMode _selectedMode = SubscriptionMode.V2RayN;

    public SubscriptionModeViewModel(IReadOnlyList<string> urls)
    {
        Urls = urls;
    }

    public IReadOnlyList<string> Urls { get; }

    public SubscriptionMode SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (_selectedMode == value)
            {
                return;
            }
            _selectedMode = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsV2RayN));
            this.RaisePropertyChanged(nameof(IsV2FlashL));
        }
    }

    public bool IsV2RayN
    {
        get => SelectedMode == SubscriptionMode.V2RayN;
        set
        {
            if (value) SelectedMode = SubscriptionMode.V2RayN;
        }
    }

    public bool IsV2FlashL
    {
        get => SelectedMode == SubscriptionMode.V2FlashL;
        set
        {
            if (value) SelectedMode = SubscriptionMode.V2FlashL;
        }
    }
}
