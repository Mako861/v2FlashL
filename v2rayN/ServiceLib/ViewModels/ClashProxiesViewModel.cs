namespace ServiceLib.ViewModels;

public partial class ClashProxiesViewModel : MyReactiveObject
{
    private const int _delayTimeout = 99999999;
    private ClashItem _clashItem = new();
    private bool _updatingRuleMode;

    public ClashProxiesViewModel()
    {
        _config = ConfigTextHandler.Config;

        ProxiesReloadCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await ProxiesReload();
        });
        ProxyDelayTestCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            if (!string.IsNullOrEmpty(SelectedDetail?.Name))
            {
                await TestProxyDelay(SelectedDetail.Name);
            }
        });

        GroupProxiesDelayTestCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await TestGroupProxiesDelay();
        });
        ProxiesSelectActivityCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SetActiveProxy();
        });

        AutoRefresh = _config.ClashUIItem.ProxiesAutoRefresh;
        SortingSelected = _config.ClashUIItem.ProxiesSorting;
        RuleModeSelected = nameof(ERuleMode.Rule);
        BlShowRuleMode = false;
        _ = UpdateModeVisibilityAsync();

        #region WhenAnyValue && ReactiveCommand

        this.WhenAnyValue(x => x.SelectedGroup)
            .Where(y => y != null && y.Name.IsNotEmpty())
            .Subscribe(_ => RefreshProxyDetails());

        this.WhenAnyValue(x => x.RuleModeSelected)
            .Where(y => !string.IsNullOrEmpty(y))
            .Skip(1)
            .SubscribeAsync(async x =>
            {
                if (_updatingRuleMode)
                {
                    return;
                }
                await SetRuleMode(x);
            });

        this.WhenAnyValue(x => x.SortingSelected)
            .Where(y => y >= 0)
            .Subscribe(_ => DoSortingSelected());

        this.WhenAnyValue(x => x.AutoRefresh)
            .Where(y => y)
            .Subscribe(_ => { _config.ClashUIItem.ProxiesAutoRefresh = AutoRefresh; });

        #endregion WhenAnyValue && ReactiveCommand

        this.WhenActivated(disposables =>
        {
            var cancelDisposable = new CancellationDisposable();
            cancelDisposable.DisposeWith(disposables);
            var token = cancelDisposable.Token;

            Task.Run(() => GetClashProxiesTask(token));
        });
    }

    public BulkObservableCollection<ClashProxyModel> ProxyGroups { get; } = [];
    public BulkObservableCollection<ClashProxyModel> ProxyDetails { get; } = [];

    public BulkObservableCollection<string> ClashModes { get; } = new(Enum.GetNames<ERuleMode>().ToList());

    [Reactive] public partial ClashProxyModel? SelectedGroup { get; set; }

    [Reactive] public partial ClashProxyModel? SelectedDetail { get; set; }

    public ReactiveCommand<RxVoid, RxVoid> ProxiesReloadCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ProxyDelayTestCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> GroupProxiesDelayTestCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ProxiesSelectActivityCmd { get; }

    [Reactive] public partial string RuleModeSelected { get; set; }

    [Reactive] public partial bool BlShowRuleMode { get; set; }

    [Reactive] public partial int SortingSelected { get; set; }

    [Reactive] public partial bool AutoRefresh { get; set; }

    /// <summary>User-facing controller error; empty when the last refresh succeeded.</summary>
    [Reactive] public partial string ControllerError { get; set; } = string.Empty;

    private void DoSortingSelected()
    {
        if (SortingSelected != _config.ClashUIItem.ProxiesSorting)
        {
            _config.ClashUIItem.ProxiesSorting = SortingSelected;
        }

        RefreshProxyDetails();
    }

    public async Task ProxiesReload()
    {
        await UpdateModeVisibilityAsync();
        await GetClashProxies();
        await GetClashModes();
    }

    #region task

    public async Task GetClashProxiesTask(CancellationToken token = default)
    {
        try
        {
            var numOfExecuted = 1;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                numOfExecuted++;
                if (!(AutoRefresh && AppManager.Instance.ShowInTaskbar &&
                      AppManager.Instance.IsRunningCore(ECoreType.sing_box)))
                {
                    continue;
                }

                if (_config.ClashUIItem.ProxiesRefreshInterval <= 0)
                {
                    continue;
                }

                if (numOfExecuted % _config.ClashUIItem.ProxiesRefreshInterval != 0)
                {
                    continue;
                }
                await GetClashProxies();
            }
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
        catch (Exception ex)
        {
            Logging.SaveLog("GetClashProxiesTask", ex);
        }
    }

    #endregion task

    #region proxy function

    private async Task SetRuleMode(string mode)
    {
        if (!BlShowRuleMode)
        {
            return;
        }
        var ret = await ClashApiManager.Instance.UpdateClashMode(mode);
        if (!ret.Success)
        {
            var message = ret.Msg ?? ResUI.OperationFailed;
            RxSchedulers.MainThreadScheduler.Schedule(() => ControllerError = message);
            NoticeManager.Instance.Enqueue(message);
            return;
        }
        RxSchedulers.MainThreadScheduler.Schedule(() => ControllerError = string.Empty);
    }

    private async Task UpdateModeVisibilityAsync()
    {
        try
        {
            var profile = await ConfigTextHandler.GetDefaultServer();
            var show = profile?.PreSocksPort != V2FluxConstants.PreSocksSentinel;
            RxSchedulers.MainThreadScheduler.Schedule(() => BlShowRuleMode = show);
        }
        catch (Exception ex)
        {
            // Mode visibility is cosmetic; a missing profile DB must not prevent
            // the controller panel from reporting its own state.
            Logging.SaveLog("UpdateModeVisibilityAsync", ex);
        }
    }

    private async Task GetClashProxies()
    {
        await UpdateModeVisibilityAsync();
        var ret = await ClashApiManager.Instance.GetProxiesResult();
        if (!ret.Success)
        {
            _clashItem = new();
            var error = ret.Msg ?? "Mihomo controller недоступен";
            RxSchedulers.MainThreadScheduler.Schedule(() =>
            {
                ControllerError = error;
                ProxyGroups.ReplaceRange([]);
                ProxyDetails.ReplaceRange([]);
                SelectedGroup = null;
                SelectedDetail = null;
            });
            return;
        }

        var item = ret.Data as ClashItem;
        _clashItem = item ?? new ClashItem();
        if (_clashItem.IsEmpty())
        {
            RxSchedulers.MainThreadScheduler.Schedule(() =>
            {
                ControllerError = string.Empty;
                ProxyGroups.ReplaceRange([]);
                ProxyDetails.ReplaceRange([]);
                SelectedGroup = null;
                SelectedDetail = null;
            });
            return;
        }

        RxSchedulers.MainThreadScheduler.Schedule(() =>
        {
            ControllerError = string.Empty;
            _ = RefreshProxyGroups();
        });
    }

    public async Task RefreshProxyGroups()
    {
        if (_clashItem.IsEmpty())
        {
            return;
        }

        var selectedName = SelectedGroup?.Name;

        var lstProxyGroups = new List<ClashProxyModel>();

        var globalName = "GLOBAL";
        foreach (var kv in _clashItem.Proxies)
        {
            if (!Global.allowSelectType.Contains(kv.Value.type?.ToLower()))
            {
                continue;
            }
            if (kv.Key == globalName)
            {
                continue;
            }
            var item = lstProxyGroups.FirstOrDefault(t => t.Name == kv.Key);
            if (item != null && item.Name.IsNotEmpty())
            {
                continue;
            }
            lstProxyGroups.Add(new ClashProxyModel
            {
                Now = kv.Value.now,
                Name = kv.Key,
                Type = kv.Value.type,
            });
        }
        if (_clashItem.Proxies.TryGetValue(globalName, out var globalProxy))
        {
            lstProxyGroups.Add(new ClashProxyModel
            {
                Now = globalProxy.now,
                Name = globalName,
                Type = globalProxy.type,
            });
        }

        ProxyGroups.ReplaceRange(lstProxyGroups);

        if (ProxyGroups is { Count: > 0 })
        {
            SelectedGroup = ProxyGroups.FirstOrDefault(t => t.Name == selectedName) ?? ProxyGroups.First();
        }
        else
        {
            SelectedGroup = null;
        }
        await Task.CompletedTask;
    }

    private void RefreshProxyDetails()
    {
        var name = SelectedGroup?.Name;
        if (name.IsNullOrEmpty())
        {
            return;
        }
        if (_clashItem.IsEmpty())
        {
            return;
        }

        _clashItem.Proxies.TryGetValue(name, out var proxy);
        if (proxy?.all == null)
        {
            return;
        }
        var dicCurrentDetails = new Dictionary<string, ClashProxyModel>();
        foreach (var item in ProxyDetails)
        {
            dicCurrentDetails.TryAdd(item.Name, item);
        }
        var lstDetails = new List<ClashProxyModel>();
        foreach (var item in proxy.all)
        {
            var proxy2 = TryGetProxy(item);
            if (proxy2 == null)
            {
                continue;
            }
            var delay = -1;
            var hasData = false;

            if (proxy2.history is { Count: > 0 })
            {
                delay = proxy2.history.Last().delay;
                hasData = true;
            }
            else if (dicCurrentDetails.TryGetValue(item, out var detail))
            {
                delay = detail.Delay;
                hasData = true;
            }

            var isValidDelay = delay is > 0 and not _delayTimeout;

            lstDetails.Add(new ClashProxyModel
            {
                IsActive = item == proxy.now,
                Name = item,
                Type = proxy2.type,
                Delay = isValidDelay ? delay : _delayTimeout,
                DelayName = !hasData ? string.Empty : (isValidDelay ? $"{delay}ms" : "-1"),
            });
        }
        // sort
        switch (SortingSelected)
        {
            case 0:
                lstDetails = lstDetails.OrderBy(t => t.Delay).ToList();
                break;

            case 1:
                lstDetails = lstDetails.OrderBy(t => t.Name).ToList();
                break;
        }
        ProxyDetails.ReplaceRange(lstDetails);
    }

    private ClashProxy? TryGetProxy(string? name)
    {
        if (name.IsNullOrEmpty())
        {
            return null;
        }
        _clashItem.Proxies.TryGetValue(name, out var proxy2);
        return proxy2;
    }

    public async Task SetActiveProxy()
    {
        var groupName = SelectedGroup?.Name;
        var nodeName = SelectedDetail?.Name;
        if (groupName.IsNullOrEmpty())
        {
            return;
        }
        if (nodeName.IsNullOrEmpty())
        {
            return;
        }
        var selectedProxy = TryGetProxy(groupName);
        if (selectedProxy is not { type: "Selector" })
        {
            NoticeManager.Instance.Enqueue(ResUI.OperationFailed);
            return;
        }

        var ret = await ClashApiManager.Instance.SetActiveProxy(groupName, nodeName);
        if (!ret.Success)
        {
            var message = ret.Msg ?? ResUI.OperationFailed;
            RxSchedulers.MainThreadScheduler.Schedule(() => ControllerError = message);
            NoticeManager.Instance.Enqueue(message);
            return;
        }

        NoticeManager.Instance.Enqueue(ResUI.OperationSuccess);
        await GetClashProxies();
    }

    private async Task GetClashModes()
    {
        var ret = await ClashApiManager.Instance.GetClashModes();
        if (ret is not { Count: > 0 })
        {
            return;
        }
        ClashModes.ReplaceRange(ret);
        var currentMode = await ClashApiManager.Instance.GetClashMode();
        if (currentMode.IsNullOrEmpty())
        {
            return;
        }
        _updatingRuleMode = true;
        try
        {
            RuleModeSelected = currentMode;
        }
        finally
        {
            _updatingRuleMode = false;
        }
    }

    private async Task TestProxyDelay(string name)
    {
        var result = await ClashApiManager.Instance.TestDelay(name, _clashItem);
        var model = new SpeedTestResult
        {
            IndexId = name,
            Delay = result.ToString(),
        };
        await ProxiesDelayTestResult(model);
    }

    private async Task TestGroupProxiesDelay()
    {
        var groupProxy = TryGetProxy(SelectedGroup.Name);
        if (!Global.allowSelectType.Contains(groupProxy?.type, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
        };
        await Parallel.ForEachAsync(groupProxy?.all ?? [], options, async (name, _) =>
        {
            await TestProxyDelay(name);
        });
    }

    public async Task ProxiesDelayTestResult(SpeedTestResult result)
    {
        var detail = ProxyDetails.FirstOrDefault(it => it.Name == result.IndexId);
        if (detail == null)
        {
            return;
        }
        var isValid = int.TryParse(result.Delay, out var delay) && delay > 0 && delay != _delayTimeout;
        detail.Delay = isValid ? delay : _delayTimeout;
        detail.DelayName = isValid ? $"{delay}ms" : "-1";
        await Task.CompletedTask;
    }

    #endregion proxy function
}
