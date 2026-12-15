namespace ServiceLib.ViewModels;

public partial class SubEditViewModel : MyReactiveObject, ICloseable
{
    public event EventHandler? RequestClose;

    [Reactive]
    public partial SubItem SelectedSource { get; set; }

    [Reactive]
    public partial ESubItemType SubItemType { get; set; }

    [Reactive]
    public partial bool IsShowSubscription { get; set; }

    [Reactive]
    public partial string CustomCoreType { get; set; }

    [Reactive]
    public partial string PrevProfile { get; set; }

    [Reactive]
    public partial string NextProfile { get; set; }

    /// <summary>Subscription type shown in the edit dialog: v2RayN, v2Flux or "Свой".</summary>
    [Reactive]
    public partial string SubscriptionMode { get; set; }

    [Reactive]
    public partial bool IsCustomSubscription { get; set; }

    public IReadOnlyList<string> SubscriptionModes { get; } = ["v2RayN", "v2Flux", "Свой"];

    private readonly string _initialSubscriptionMode;

    public ReactiveCommand<RxVoid, RxVoid> SelectPrevProfileCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SelectNextProfileCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SaveCmd { get; }

    public SubEditViewModel(SubItem subItem)
    {
        _config = ConfigTextHandler.Config;

        SelectPrevProfileCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            var profileItem = await SelectProfileAsync();
            if (profileItem != null)
            {
                PrevProfile = profileItem.Remarks;
            }
        });
        SelectNextProfileCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            var profileItem = await SelectProfileAsync();
            if (profileItem != null)
            {
                NextProfile = profileItem.Remarks;
            }
        });
        SaveCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SaveSubAsync();
        });

        SelectedSource = subItem.Id.IsNullOrEmpty() ? subItem : JsonUtils.DeepCopy(subItem);
        SubItemType = subItem.Id.IsNullOrEmpty() ? ESubItemType.Subscription : subItem.SubItemType;
        CustomCoreType = SelectedSource.CustomCoreType?.ToString() ?? string.Empty;
        SubscriptionMode = DetectSubscriptionMode(SelectedSource);
        _initialSubscriptionMode = SubscriptionMode;
        IsCustomSubscription = SubscriptionMode == "Свой";
        PrevProfile = SelectedSource.PrevProfile;
        NextProfile = SelectedSource.NextProfile;

        this.WhenAnyValue(x => x.SubItemType)
            .Subscribe(type => IsShowSubscription = type == ESubItemType.Subscription);
        this.WhenAnyValue(x => x.SubscriptionMode)
            .Subscribe(mode => IsCustomSubscription = mode == "Свой");
    }

    private async Task SaveSubAsync()
    {
        var remarks = SelectedSource.Remarks;
        if (remarks.IsNullOrEmpty())
        {
            NoticeManager.Instance.Enqueue(ResUI.PleaseFillRemarks);
            return;
        }

        if (SubItemType is not (ESubItemType.Group or ESubItemType.Subscription))
        {
            NoticeManager.Instance.Enqueue(ResUI.OperationFailed);
            return;
        }

        if (SubItemType == ESubItemType.Subscription)
        {
            var url = SelectedSource.Url;
            if (url.IsNullOrEmpty())
            {
                NoticeManager.Instance.Enqueue(ResUI.InvalidUrlTip);
                return;
            }
            var uri = Utils.TryUri(url);
            if (uri == null)
            {
                NoticeManager.Instance.Enqueue(ResUI.InvalidUrlTip);
                return;
            }
            //Do not allow http protocol
            if (url.StartsWith(Global.HttpProtocol) && !Utils.IsPrivateNetwork(uri.IdnHost))
            {
                NoticeManager.Instance.Enqueue(ResUI.InsecureUrlProtocol);
                //return;
            }

            if (!HttpRequestHeadersHelper.TryParse(SelectedSource.RequestHeaders, out _))
            {
                NoticeManager.Instance.Enqueue(ResUI.SubRequestHeadersInvalid);
                return;
            }
        }

        SelectedSource.SubItemType = SubItemType;
        SelectedSource.CustomCoreType = Enum.TryParse<ECoreType>(CustomCoreType, out var coreType) ? coreType : null;
        SelectedSource.PrevProfile = PrevProfile;
        SelectedSource.NextProfile = NextProfile;
        ApplySubscriptionMode();

        var result = await ConfigDbHandler.AddSubItem(SelectedSource);
        if (result == 0)
        {
            if (!string.Equals(_initialSubscriptionMode, SubscriptionMode, StringComparison.Ordinal))
            {
                NoticeManager.Instance.Enqueue("Тип подписки изменён. Обновите подписку, чтобы применить его к профилям.");
            }
            else
            {
                NoticeManager.Instance.Enqueue(ResUI.OperationSuccess);
            }
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            NoticeManager.Instance.Enqueue(result == ConfigDbHandler.DuplicateSubscriptionUrl
                ? ConfigDbHandler.DuplicateSubscriptionMessage : ResUI.OperationFailed);
        }
    }

    private static string DetectSubscriptionMode(SubItem item)
    {
        var ua = item.UserAgent ?? string.Empty;
        if (item.PreSocksPort == V2FlashLConstants.PreSocksSentinel ||
            ua.StartsWith(V2FlashLConstants.UserAgentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "v2Flux";
        }
        if (item.CustomCoreType is not null)
        {
            return "Свой";
        }
        if (!string.IsNullOrEmpty(ua) &&
            !ua.StartsWith(V2FlashLConstants.LegacyUserAgentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "Свой";
        }
        return "v2RayN";
    }

    private void ApplySubscriptionMode()
    {
        switch (SubscriptionMode)
        {
            case "v2Flux":
                SelectedSource.UserAgent = V2FlashLConstants.UserAgentV2FlashL;
                SelectedSource.PreSocksPort = V2FlashLConstants.PreSocksSentinel;
                SelectedSource.CustomCoreType = ECoreType.Xray;
                break;
            case "Свой":
                // Custom mode: keep the fields the user filled in, but do not
                // leave the managed sentinel that would force v2FlashL behavior.
                if (SelectedSource.PreSocksPort == V2FlashLConstants.PreSocksSentinel)
                {
                    SelectedSource.PreSocksPort = 0;
                }
                if (SelectedSource.UserAgent?.StartsWith(V2FlashLConstants.UserAgentPrefix, StringComparison.OrdinalIgnoreCase) == true)
                {
                    SelectedSource.UserAgent = string.Empty;
                }
                // A custom core marker distinguishes "Свой" from stock v2RayN.
                SelectedSource.CustomCoreType ??= ECoreType.Xray;
                break;
            default:
                SelectedSource.UserAgent = V2FlashLConstants.UserAgentV2RayN;
                SelectedSource.PreSocksPort = 0;
                SelectedSource.CustomCoreType = null;
                break;
        }
    }

    private async Task<ProfileItem?> SelectProfileAsync()
    {
        var profileSelectViewModel = new ProfilesSelectViewModel();
        profileSelectViewModel.SetConfigTypeFilter([EConfigType.Custom], exclude: true);
        var result = await AppManager.Instance.WindowDialog.ShowDialogAsync(profileSelectViewModel);
        if (result != true)
        {
            return null;
        }
        var profileItem = await profileSelectViewModel.GetProfileItem();
        return profileItem;
    }
}
