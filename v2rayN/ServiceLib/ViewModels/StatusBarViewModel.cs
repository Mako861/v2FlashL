using ServiceLib.V2Flux;

namespace ServiceLib.ViewModels;

public partial class StatusBarViewModel : MyReactiveObject
{
    public Interaction<string, RxVoid> SetClipboardDataInteraction { get; } = new();
    public Interaction<RxVoid, string?> PasswordInputInteraction { get; } = new();
    public Interaction<RxVoid, RxVoid> DispatcherRefreshIconInteraction { get; } = new();
    public EventChannel<bool> SubscriptionsUpdateRequested { get; } = new();
    public EventChannel<bool?> ShowHideWindowRequested { get; } = new();

    private static readonly Lazy<StatusBarViewModel> _instance = new(() => new());
    public static StatusBarViewModel Instance => _instance.Value;

    public EventChannel<RxVoid> ReloadRequested { get; } = new();
    public EventChannel<RxVoid> AddServerViaScanRequested { get; } = new();
    public EventChannel<RxVoid> AddServerViaClipboardRequested { get; } = new();

    #region ObservableCollection

    public BulkObservableCollection<RoutingItem> RoutingItems { get; } = [];

    [Reactive]
    public partial RoutingItem SelectedRouting { get; set; }

    private const string V2FluxRoutingGlobalId = "v2flux:global";
    private const string V2FluxRoutingRulesId = "v2flux:rules";
    private readonly SemaphoreSlim _routingRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _routingChangeLock = new(1, 1);
    private bool _updatingRoutings;

    #endregion ObservableCollection

    public ReactiveCommand<RxVoid, RxVoid> AddServerViaClipboardCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> AddServerViaScanCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SubUpdateCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SubUpdateViaProxyCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> CopyProxyCmdToClipboardCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> NotifyLeftClickCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ShowWindowCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> HideWindowCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ToggleKillSwitchCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ExportDiagnosticLogCmd { get; }

    #region System Proxy

    [Reactive]
    public partial bool BlSystemProxyClear { get; set; }

    [Reactive]
    public partial bool BlSystemProxySet { get; set; }

    [Reactive]
    public partial bool BlSystemProxyNothing { get; set; }

    [Reactive]
    public partial bool BlSystemProxyPac { get; set; }

    public ReactiveCommand<RxVoid, RxVoid> SystemProxyClearCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SystemProxySetCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SystemProxyNothingCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> SystemProxyPacCmd { get; }

    [Reactive]
    public partial int SystemProxySelected { get; set; }

    [Reactive]
    public partial bool BlSystemProxyPacVisible { get; set; }

    [Reactive]
    public partial bool BlSystemProxyVisible { get; set; }

    #endregion System Proxy

    #region UI

    [Reactive]
    public partial string InboundDisplay { get; set; }

    [Reactive]
    public partial string InboundLanDisplay { get; set; }

    [Reactive]
    public partial string RunningServerDisplay { get; set; }

    [Reactive]
    public partial string RunningServerToolTipText { get; set; }

    [Reactive]
    public partial string RunningInfoDisplay { get; set; }

    [Reactive]
    public partial string SpeedProxyDisplay { get; set; }

    [Reactive]
    public partial string SpeedDirectDisplay { get; set; }

    [Reactive]
    public partial bool EnableTun { get; set; }

    [Reactive]
    public partial bool BlIsNonWindows { get; set; }

    private static readonly TimeSpan TunPreflightWait = TimeSpan.FromSeconds(15);
    private readonly TaskCompletionSource _tunPreflightTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _tunPreflightRunning;
    private bool _tunToggleBusy;
    private bool _suppressTunChange;

    public bool TunPreflightReady { get; private set; }

    public Interaction<string, bool> ShowYesNoInteraction { get; } = new();

    [Reactive]
    public partial string HealthText { get; set; }

    [Reactive]
    public partial string HealthTooltip { get; set; }

    [Reactive]
    public partial string HealthTitle { get; set; }

    [Reactive]
    public partial string HealthDetail { get; set; }

    [Reactive]
    public partial bool IsHealthBusy { get; set; }

    [Reactive]
    public partial string HealthBusyDetail { get; set; }

    private int _healthBusyCount;

    private void BeginHealthBusy(string detail)
    {
        _healthBusyCount++;
        HealthBusyDetail = detail;
        IsHealthBusy = true;
    }

    private void EndHealthBusy()
    {
        if (--_healthBusyCount == 0)
        {
            IsHealthBusy = false;
            RefreshHealth();
        }
    }

    [Reactive]
    public partial bool KillSwitchOn { get; set; }

    [Reactive]
    public partial string KillSwitchText { get; set; }

    public string KillSwitchTooltip => "Kill Switch: hard-режим блокирует прямой выход трафика при сбое ядер/TUN (Windows WFP, Linux nftables); soft — только останавливает ядра. Снятие — переключатель; при закрытии приложения снимается автоматически.";

    #endregion UI

    public StatusBarViewModel()
    {
        _config = ConfigTextHandler.Config;
        SelectedRouting = new();
        RunningServerToolTipText = GetRunningServerToolTipText("-");
        BlSystemProxyPacVisible = Utils.IsWindows();
        BlSystemProxyVisible = false;
        BlIsNonWindows = Utils.IsNonWindows();
        _config.V2FluxItem ??= new();
        HealthText = "ℹ️ Проверка состояния клиента…";
        HealthTooltip = "Проверяем состояние TUN, ядер и Kill Switch.";
        HealthTitle = "Проверка состояния клиента…";
        HealthDetail = HealthTooltip;
        HealthBusyDetail = "Применяем изменения…";
        _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
        KillSwitchOn = V2FluxHost.Current.KillSwitchEnabled;
        RefreshKillSwitchStatus();

        _config.TunModeItem ??= new();
        // Mirror the persisted switch position. Never erase ON merely because
        // the process is not privileged yet: startup asks for UAC/sudo itself.
        EnableTun = _config.TunModeItem.EnableTun;

        #region WhenAnyValue && ReactiveCommand

        this.WhenAnyValue(x => x.SelectedRouting)
            .Where(y => y != null && !y.Remarks.IsNullOrEmpty())
            .SubscribeAsync(async selected => await RoutingSelectedChangedAsync(selected));

        SystemProxySelected = (int)_config.SystemProxyItem.SysProxyType;
        this.WhenAnyValue(x => x.SystemProxySelected)
            .Where(y => y >= 0)
            .SubscribeAsync(async _ => await DoSystemProxySelected());

        this.WhenAnyValue(x => x.EnableTun)
            .SubscribeAsync(async _ => await DoEnableTun());

        CopyProxyCmdToClipboardCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await CopyProxyCmdToClipboard();
        });

        NotifyLeftClickCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            ShowHideWindowRequested.Publish(null);
            await Task.CompletedTask;
        });
        ShowWindowCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            ShowHideWindowRequested.Publish(true);
            await Task.CompletedTask;
        });
        HideWindowCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            ShowHideWindowRequested.Publish(false);
            await Task.CompletedTask;
        });
        ToggleKillSwitchCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            var target = !KillSwitchOn;
            var disarm = target ? null : await V2FluxHost.Current.DisarmHardKillSwitchAsync();
            await V2FluxHost.Current.SetKillSwitchAsync(target);
            KillSwitchOn = V2FluxHost.Current.KillSwitchEnabled;
            RefreshKillSwitchStatus();
            RefreshHealth();
            if (!target && disarm is { Success: false })
            {
                NoticeManager.Instance.SendMessageEx($"Не удалось снять Kill Switch: {disarm.Msg}. Сеть может оставаться заблокированной — проверьте статус и команды восстановления.");
            }
            else if (KillSwitchOn)
            {
                var hard = _config.V2FluxItem?.KillSwitchHard == true;
                NoticeManager.Instance.SendMessageEx(hard
                    ? "Kill Switch активен (hard): при сбое ядер/TUN прямой выход блокируется. Снятие — переключателем или меню v2Flux."
                    : "Kill Switch активен (soft): при сбое ядер/TUN пара останавливается, но прямой выход в сеть не блокируется. Для блокировки включите Hard Kill Switch в настройках.");
            }
            else
            {
                NoticeManager.Instance.SendMessageEx("Kill Switch снят. Настройка сохранена; работающий VPN не перезапускался.");
            }
        });
        ExportDiagnosticLogCmd = ReactiveCommand.CreateFromTask(ExportDiagnosticLog);

        AddServerViaClipboardCmd = ReactiveCommand.CreateFromTask(async () =>
            {
                await AddServerViaClipboard();
            });
        AddServerViaScanCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await AddServerViaScan();
        });
        SubUpdateCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await UpdateSubscriptionProcess(false);
        });
        SubUpdateViaProxyCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await UpdateSubscriptionProcess(true);
        });

        //System proxy
        SystemProxyClearCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SetListenerType(ESysProxyType.ForcedClear);
        });
        SystemProxySetCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SetListenerType(ESysProxyType.ForcedChange);
        });
        SystemProxyNothingCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SetListenerType(ESysProxyType.Unchanged);
        });
        SystemProxyPacCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await SetListenerType(ESysProxyType.Pac);
        });

        #endregion WhenAnyValue && ReactiveCommand

        #region AppEvents

        AppEvents.DispatcherStatisticsRequested
            .AsObservable()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .SubscribeAsync(async result => await UpdateStatistics(result));

        AppEvents.SysProxyChangeRequested
            .AsObservable()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .SubscribeAsync(async result => await SetListenerType(result));

        #endregion AppEvents

        _ = Init();
    }

    private async Task Init()
    {
        RefreshHealth();
        await ConfigDbHandler.InitBuiltinRouting();
        await RefreshRoutingsMenu();
        await InboundDisplayStatus();
        await SysProxyHandler.UpdateSysProxy(_config, true);
        await ConfigTextHandler.SaveConfig();
        // The view refreshes its icon on initialization; interaction handlers are not registered yet.
        await ChangeSystemProxyAsync(_config.SystemProxyItem.SysProxyType, false);
        if (KillSwitchOn)
        {
            var hard = _config.V2FluxItem?.KillSwitchHard == true;
            NoticeManager.Instance.SendMessageEx(hard
                ? "Kill Switch активен (hard): при сбое ядер/TUN прямой выход блокируется. Снять: переключатель в статус-баре или трее."
                : "Kill Switch активен (soft): при сбое ядер/TUN пара останавливается, но прямой выход в сеть не блокируется; снять — переключатель в статус-баре или трее.");
        }
    }

    private async Task CopyProxyCmdToClipboard()
    {
        var cmd = Utils.IsWindows() ? "set" : "export";
        var address = $"{Global.Loopback}:{AppManager.Instance.GetLocalPort(EInboundProtocol.socks)}";

        var sb = new StringBuilder();
        sb.AppendLine($"{cmd} http_proxy={Global.HttpProtocol}{address}");
        sb.AppendLine($"{cmd} https_proxy={Global.HttpProtocol}{address}");
        sb.AppendLine($"{cmd} all_proxy={Global.Socks5Protocol}{address}");
        sb.AppendLine("");
        sb.AppendLine($"{cmd} HTTP_PROXY={Global.HttpProtocol}{address}");
        sb.AppendLine($"{cmd} HTTPS_PROXY={Global.HttpProtocol}{address}");
        sb.AppendLine($"{cmd} ALL_PROXY={Global.Socks5Protocol}{address}");

        if (Utils.IsWindows())
        {
            // The CMD "set" lines above are harmless in PowerShell, so both shells can use the same clipboard text.
            // Environment variable names are case-insensitive on Windows, so the lowercase names are enough.
            sb.AppendLine("");
            sb.AppendLine($"$env:http_proxy=\"{Global.HttpProtocol}{address}\"");
            sb.AppendLine($"$env:https_proxy=\"{Global.HttpProtocol}{address}\"");
            sb.AppendLine($"$env:all_proxy=\"{Global.Socks5Protocol}{address}\"");
        }

        await SetClipboardDataInteraction.HandleSafe(sb.ToString());
    }

    private async Task AddServerViaClipboard()
    {
        AddServerViaClipboardRequested.Publish();
        await Task.Delay(1000);
    }

    private async Task AddServerViaScan()
    {
        AddServerViaScanRequested.Publish();
        await Task.Delay(1000);
    }

    private async Task UpdateSubscriptionProcess(bool blProxy)
    {
        SubscriptionsUpdateRequested.Publish(blProxy);
        await Task.Delay(1000);
    }

    public async Task RefreshServersBiz()
    {
        //display running server
        var running = await ConfigTextHandler.GetDefaultServer();
        if (running != null)
        {
            RunningServerDisplay = running.GetSummary();
            RunningServerToolTipText = GetRunningServerToolTipText(RunningServerDisplay);
        }
        else
        {
            RunningServerDisplay = "Профиль не выбран";
            RunningServerToolTipText = GetRunningServerToolTipText(RunningServerDisplay);
        }
        await RefreshRoutingsMenu();
    }

    private string GetRunningServerToolTipText(string serverInfo)
    {
        return serverInfo;
    }

    public async Task<AvailabilityCheckResult?> TestServerAvailability()
    {
        var item = await ConfigTextHandler.GetDefaultServer();
        if (item == null)
        {
            return null;
        }

        await TestServerAvailabilitySub(ResUI.Speedtesting);

        var result = await Task.Run(ConnectionHandler.RunAvailabilityCheck);
        var msg = string.Format(ResUI.TestMeOutput, result.Time, result.Ip);

        var ip = result.GetValidIp();
        if (ip.IsNotEmpty())
        {
            ProfileExManager.Instance.SetTestIpInfo(item.IndexId, ip);
        }
        if (result.Time > 0)
        {
            ProfileExManager.Instance.SetTestDelay(item.IndexId, result.Time);
        }

        NoticeManager.Instance.SendMessageEx(msg);
        await TestServerAvailabilitySub(msg);
        return result;
    }

    private async Task TestServerAvailabilitySub(string msg)
    {
        RxSchedulers.MainThreadScheduler.Schedule(() =>
        {
            _ = TestServerAvailabilityResult(msg);
        });
        await Task.CompletedTask;
    }

    public async Task TestServerAvailabilityResult(string msg)
    {
        RunningInfoDisplay = msg;
        await Task.CompletedTask;
    }

    #region System proxy and Routings

    private async Task SetListenerType(ESysProxyType type)
    {
        if (_config.SystemProxyItem.SysProxyType == type)
        {
            return;
        }
        _config.SystemProxyItem.SysProxyType = type;
        await ChangeSystemProxyAsync(type, true);
        NoticeManager.Instance.SendMessageEx($"{ResUI.TipChangeSystemProxy} - {_config.SystemProxyItem.SysProxyType}");

        SystemProxySelected = (int)_config.SystemProxyItem.SysProxyType;
        await ConfigTextHandler.SaveConfig();
    }

    public async Task ChangeSystemProxyAsync(ESysProxyType type, bool blChange)
    {
        await SysProxyHandler.UpdateSysProxy(_config, false);

        BlSystemProxyClear = type == ESysProxyType.ForcedClear;
        BlSystemProxySet = type == ESysProxyType.ForcedChange;
        BlSystemProxyNothing = type == ESysProxyType.Unchanged;
        BlSystemProxyPac = type == ESysProxyType.Pac;

        if (blChange)
        {
            await DispatcherRefreshIconInteraction.HandleSafe(RxVoid.Default);
        }
    }

    public async Task RefreshRoutingsMenu()
    {
        // Serialize refreshes: a profile switch can issue this twice, and the
        // older DB query must not overwrite the newer selector state.
        await _routingRefreshLock.WaitAsync();
        try
        {
            var profile = await ConfigTextHandler.GetDefaultServer();
            var managed = profile?.PreSocksPort == V2FluxConstants.PreSocksSentinel;
            if (managed)
            {
                _config.V2FluxItem ??= new();
                var mode = _config.V2FluxItem.RoutingMode?.ToLowerInvariant();
                var global = new RoutingItem
                {
                    Id = V2FluxRoutingGlobalId,
                    Remarks = "Global",
                    IsActive = mode == "global",
                    RuleNum = 0,
                };
                var rules = new RoutingItem
                {
                    Id = V2FluxRoutingRulesId,
                    Remarks = "Rules",
                    IsActive = mode != "global",
                    RuleNum = 1,
                };
                _updatingRoutings = true;
                try
                {
                    RoutingItems.ReplaceRange([global, rules]);
                    SelectedRouting = global.IsActive ? global : rules;
                }
                finally
                {
                    _updatingRoutings = false;
                }
                return;
            }

            var routings = await ConfigDbQuery.RoutingItems();
            _updatingRoutings = true;
            try
            {
                RoutingItems.ReplaceRange(routings);
                SelectedRouting = routings.FirstOrDefault(t => t.IsActive == true);
            }
            finally
            {
                _updatingRoutings = false;
            }
        }
        finally
        {
            _routingRefreshLock.Release();
        }
    }

    private async Task RoutingSelectedChangedAsync(RoutingItem selected)
    {
        if (_updatingRoutings || selected == null)
        {
            return;
        }

        await _routingChangeLock.WaitAsync();
        BeginHealthBusy("Применяем режим маршрутизации…");
        try
        {
            if (selected.Id is V2FluxRoutingGlobalId or V2FluxRoutingRulesId)
            {
                var mode = selected.Id == V2FluxRoutingGlobalId ? "global" : "rule";
                _config.V2FluxItem ??= new();
                if (!string.Equals(_config.V2FluxItem.RoutingMode, mode, StringComparison.OrdinalIgnoreCase))
                {
                    var previous = _config.V2FluxItem.RoutingMode;
                    _config.V2FluxItem.RoutingMode = mode;
                    if (await ConfigTextHandler.SaveConfig() != 0)
                    {
                        _config.V2FluxItem.RoutingMode = previous;
                        if (ReferenceEquals(SelectedRouting, selected))
                        {
                            await RefreshRoutingsMenu();
                        }
                        NoticeManager.Instance.SendMessageEx("Не удалось сохранить режим маршрутизации.");
                        return;
                    }
                    var modeText = mode == "global"
                        ? "v2Flux: Global — трафик через Xray, кроме системных исключений и правил Global (RU по умолчанию — напрямую)."
                        : "v2Flux: Rules — правила из подписки.";
                    // A running managed pair can switch mode in-place via the
                    // Mihomo controller without recreating TUN; fall back to a
                    // full reload only when hot reload is unavailable.
                    var hotReload = await V2FluxHost.Current.TryHotReloadConfigAsync();
                    if (hotReload.Success)
                    {
                        NoticeManager.Instance.SendMessageEx(modeText + " Применено без перезапуска ядер.");
                    }
                    else
                    {
                        NoticeManager.Instance.SendMessageEx(modeText);
                        ReloadRequested.Publish();
                    }
                    await DispatcherRefreshIconInteraction.HandleSafe(RxVoid.Default);
                }
                return;
            }

            var item = await ConfigDbQuery.GetRoutingItem(selected.Id);
            if (item is null)
            {
                return;
            }

            if (await ConfigDbHandler.SetDefaultRouting(item) == 0)
            {
                NoticeManager.Instance.SendMessageEx(ResUI.TipChangeRouting);
                ReloadRequested.Publish();
                await DispatcherRefreshIconInteraction.HandleSafe(RxVoid.Default);
            }
        }
        finally
        {
            EndHealthBusy();
            _routingChangeLock.Release();
        }
    }

    private async Task DoSystemProxySelected()
    {
        if (_config.SystemProxyItem.SysProxyType == (ESysProxyType)SystemProxySelected)
        {
            return;
        }
        await SetListenerType((ESysProxyType)SystemProxySelected);
    }

    private async Task DoEnableTun()
    {
        if (_suppressTunChange)
        {
            return;
        }
        await RunTunTransitionLoopAsync(publishReload: true);
    }

    /// <summary>
    /// Explicit TUN switch transition used by the status bar toggle and by
    /// managed-profile activation. Serializes with the switch event, persists
    /// the desired position before slow work, and keeps UI/config/runtime
    /// aligned even when the user flips the switch during a transition.
    /// </summary>
    public async Task<bool> SetTunDesiredAsync(bool desired, bool publishReload = true)
    {
        if (_config.TunModeItem.EnableTun == desired && EnableTun == desired)
        {
            return true;
        }
        if (_tunToggleBusy)
        {
            SetTunUi(desired);
            return false;
        }
        SetTunUi(desired);
        await RunTunTransitionLoopAsync(publishReload);
        return _config.TunModeItem.EnableTun == desired && EnableTun == desired;
    }

    private void SetTunUi(bool value)
    {
        _suppressTunChange = true;
        try
        {
            EnableTun = value;
        }
        finally
        {
            _suppressTunChange = false;
        }
    }

    private async Task RunTunTransitionLoopAsync(bool publishReload)
    {
        if (_tunToggleBusy)
        {
            return;
        }
        _tunToggleBusy = true;
        BeginHealthBusy(EnableTun ? "Настраиваем TUN и запускаем VPN…" : "Останавливаем VPN и отключаем TUN…");
        try
        {
            while (_config.TunModeItem.EnableTun != EnableTun)
            {
                var desired = EnableTun;
                if (desired)
                {
                    await ApplyTunOnAsync(publishReload);
                }
                else
                {
                    await ApplyTunOffAsync();
                }
            }
        }
        finally
        {
            _tunToggleBusy = false;
            EndHealthBusy();
        }
    }

    private async Task ApplyTunOffAsync()
    {
        // TUN off is the main "stop VPN" action: traffic goes directly through
        // the user's network. Ask for confirmation if enabled.
        if (_config.V2FluxItem?.ConfirmTunDisable != false)
        {
            var confirmed = await ShowYesNoInteraction.HandleSafe(
                "Отключить TUN и остановить VPN? Трафик пойдёт напрямую через сеть пользователя.");
            if (!confirmed)
            {
                SetTunUi(true);
                return;
            }
        }

        // Persist the user's OFF choice after confirmation and before slow
        // disarm/stop work, so closing/killing the app remembers OFF.
        var previous = _config.TunModeItem.EnableTun;
        _config.TunModeItem.EnableTun = false;
        if (await ConfigTextHandler.SaveConfig() != 0)
        {
            _config.TunModeItem.EnableTun = previous;
            SetTunUi(true);
            NoticeManager.Instance.SendMessageEx("Не удалось сохранить настройку TUN. TUN остаётся включённым.");
            return;
        }

        // Do not report a direct network if the OS guard could not be removed:
        // keep the switch ON and the saved position ON instead.
        var disarm = await V2FluxHost.Current.DisarmHardKillSwitchAsync();
        if (!disarm.Success)
        {
            _config.TunModeItem.EnableTun = previous;
            await ConfigTextHandler.SaveConfig();
            SetTunUi(true);
            NoticeManager.Instance.SendMessageEx($"Не удалось снять Kill Switch: {disarm.Msg ?? "неизвестная ошибка"}. TUN остаётся включённым.");
            return;
        }

        await CoreManager.Instance.CoreStop();
        SetTunUi(false);
        NoticeManager.Instance.SendMessageEx("TUN отключён. VPN остановлен, трафик идёт напрямую.");
    }

    private async Task ApplyTunOnAsync(bool publishReload)
    {
        var previous = _config.TunModeItem.EnableTun;

        // Persist ON before requesting privileges or restarting: an elevated
        // restart must come back with TUN ON, not OFF.
        _config.TunModeItem.EnableTun = true;
        if (await ConfigTextHandler.SaveConfig() != 0)
        {
            _config.TunModeItem.EnableTun = previous;
            SetTunUi(false);
            NoticeManager.Instance.SendMessageEx("Не удалось сохранить настройку TUN. TUN не включён.");
            return;
        }

        if (!AllowEnableTun())
        {
            if (Utils.IsWindows())
            {
                NoticeManager.Instance.SendMessageEx("Для TUN нужны права администратора: приложение перезапустится с повышенными правами (это может занять несколько секунд).");
                if (await AppManager.Instance.RebootAsAdmin())
                {
                    // This process exits; the elevated instance restores TUN=ON.
                    return;
                }
                _config.TunModeItem.EnableTun = previous;
                await ConfigTextHandler.SaveConfig();
                SetTunUi(false);
                NoticeManager.Instance.SendMessageEx("Права администратора не получены. TUN не включён.");
                return;
            }

            var password = await PasswordInputInteraction.HandleSafe(RxVoid.Default);
            if (password.IsNullOrEmpty())
            {
                _config.TunModeItem.EnableTun = previous;
                await ConfigTextHandler.SaveConfig();
                SetTunUi(false);
                return;
            }
        }

        SetTunUi(true);
        if (publishReload)
        {
            ReloadRequested.Publish();
        }
        NoticeManager.Instance.SendMessageEx("TUN включён. VPN запускается.");
    }

    private bool AllowEnableTun()
    {
        if (Utils.IsWindows())
        {
            return Utils.IsAdministrator();
        }
        else if (Utils.IsLinux())
        {
            return Environment.IsPrivilegedProcess || AppManager.Instance.LinuxSudoPwd.IsNotEmpty();
        }
        else if (Utils.IsMacOS())
        {
            return Environment.IsPrivilegedProcess || AppManager.Instance.LinuxSudoPwd.IsNotEmpty();
        }
        return false;
    }

    public void MarkTunPreflightReady()
    {
        TunPreflightReady = true;
        _tunPreflightTcs.TrySetResult();
    }

    private async Task WaitForTunPreflightAsync()
    {
        if (TunPreflightReady)
        {
            return;
        }
        try
        {
            await _tunPreflightTcs.Task.WaitAsync(TunPreflightWait);
        }
        catch (TimeoutException)
        {
            Logging.SaveLog("StatusBarViewModel: TUN preflight handlers did not become ready in time");
        }
    }

    /// <summary>
    /// Startup restore for a persisted TUN=ON position. The profile itself is
    /// started by MainWindowViewModel.Reload(true) only after this returns true.
    /// Missing privileges are requested without rewriting the saved position:
    /// if elevation/sudo is cancelled the switch stays ON (pending) and the
    /// app keeps running; the next launch retries the restore.
    /// </summary>
    public async Task<bool> EnsureStartupTunPrivilegesAsync()
    {
        if (_config.TunModeItem.EnableTun != true || _tunPreflightRunning)
        {
            return false;
        }
        if (AllowEnableTun())
        {
            return true;
        }
        _tunPreflightRunning = true;
        try
        {
            if (Utils.IsWindows())
            {
                NoticeManager.Instance.SendMessageEx("Для TUN нужны права администратора: приложение перезапустится с повышенными правами (это может занять несколько секунд).");
                if (!await AppManager.Instance.RebootAsAdmin())
                {
                    NoticeManager.Instance.SendMessageEx("TUN включён в настройках, но права администратора не получены. Запустите приложение от имени администратора или выключите TUN.");
                }
                return false;
            }

            await WaitForTunPreflightAsync();
            var password = await PasswordInputInteraction.HandleSafe(RxVoid.Default);
            if (password.IsNullOrEmpty())
            {
                NoticeManager.Instance.SendMessageEx("TUN включён в настройках, но не удалось получить права sudo. Запустите приложение с правами или выключите TUN.");
                return false;
            }
            return true;
        }
        finally
        {
            _tunPreflightRunning = false;
        }
    }

    public void RefreshHealth()
    {
        var host = V2FluxHost.Current;
        var guardStatus = host.EgressGuardStatus;
        if (host.IsHardKillSwitchArmed)
        {
            HealthText = "⛔ Проблема: сеть заблокирована Kill Switch";
            HealthTooltip = "Снимите Kill Switch переключателем в статус-баре или трее либо через меню v2Flux → «Снять Kill Switch сейчас» в главном окне.";
        }
        else if (guardStatus != null && (guardStatus.Contains("error", StringComparison.OrdinalIgnoreCase)
                     || guardStatus.Contains("disarm", StringComparison.OrdinalIgnoreCase)
                     || guardStatus.Contains("recovery", StringComparison.OrdinalIgnoreCase)
                     || guardStatus.Contains("failed", StringComparison.OrdinalIgnoreCase)))
        {
            HealthText = "⚠️ Проблема в Kill Switch";
            HealthTooltip = "Проверьте настройки Kill Switch.";
        }
        else if (!EnableTun)
        {
            HealthText = "ℹ️ VPN выключен (TUN OFF)";
            HealthTooltip = "Включите TUN, чтобы использовать VPN.";
        }
        else if (!CoreManager.Instance.IsManagedCoreRunning && AppManager.Instance.RunningCoreType == default)
        {
            HealthText = "⚠️ TUN включён, но VPN не запущен";
            HealthTooltip = "Выберите и запустите профиль или выключите TUN.";
        }
        else if (CoreManager.Instance.IsManagedCoreRunning && !CoreManager.Instance.IsTunInterfacePresent)
        {
            HealthText = "⚠️ Ядра запущены, но TUN не поднялся";
            HealthTooltip = "Mihomo работает, но сетевой адаптер TUN не найден. Проверьте права администратора, Wintun и порты; при необходимости перезапустите профиль.";
        }
        else
        {
            HealthText = "✅ VPN запущен";
            HealthTooltip = "Ядра запущены. Чтобы убедиться, что трафик идёт через VPN, откройте «Соединения» и включите «Автообновление» — появление строк означает готовность.";
        }

        // HealthText remains unchanged for existing consumers; the banner uses
        // an emoji-independent title and the existing actionable tooltip.
        var separator = HealthText.IndexOf(' ');
        HealthTitle = separator >= 0 ? HealthText[(separator + 1)..] : HealthText;
        HealthDetail = HealthTooltip;
    }

    public void RefreshKillSwitchStatus()
    {
        var hardArmed = V2FluxHost.Current.IsHardKillSwitchArmed;
        var hardConfigured = _config.V2FluxItem?.KillSwitchHard == true;
        // Settings can be changed from another window; keep the bar switch in sync.
        KillSwitchOn = V2FluxHost.Current.KillSwitchEnabled;
        KillSwitchText = KillSwitchOn
            ? (hardArmed ? "Kill Switch: ON (hard, блокирует)" : hardConfigured ? "Kill Switch: ON (hard)" : "Kill Switch: ON (soft)")
            : "Kill Switch: OFF";
    }

    private async Task ExportDiagnosticLog()
    {
        var result = await V2FluxHost.Current.ExportDiagnosticLogAsync();
        if (result.Success && result.Data is string path)
        {
            NoticeManager.Instance.SendMessageEx($"Диагностический лог: {path}");
            return;
        }
        NoticeManager.Instance.SendMessageEx(result.Msg ?? "Не удалось создать диагностический лог.");
    }

    #endregion System proxy and Routings

    #region UI

    public async Task InboundDisplayStatus()
    {
        StringBuilder sb = new();
        sb.Append($"[{EInboundProtocol.mixed}:{AppManager.Instance.GetLocalPort(EInboundProtocol.socks)}");
        if (_config.Inbound.First().SecondLocalPortEnabled)
        {
            sb.Append($",{AppManager.Instance.GetLocalPort(EInboundProtocol.socks2)}");
        }
        sb.Append(']');
        InboundDisplay = $"{ResUI.LabLocal}:{sb}";

        if (_config.Inbound.First().AllowLANConn)
        {
            var lan = _config.Inbound.First().NewPort4LAN
                ? $"[{EInboundProtocol.mixed}:{AppManager.Instance.GetLocalPort(EInboundProtocol.socks3)}]"
                : $"[{EInboundProtocol.mixed}:{AppManager.Instance.GetLocalPort(EInboundProtocol.socks)}]";
            InboundLanDisplay = $"{ResUI.LabLAN}:{lan}";
        }
        else
        {
            InboundLanDisplay = $"{ResUI.LabLAN}:{Global.None}";
        }
        await Task.CompletedTask;
    }

    public async Task UpdateStatistics(ServerSpeedItem update)
    {
        if (!_config.GuiItem.DisplayRealTimeSpeed)
        {
            return;
        }

        try
        {
            if (AppManager.Instance.IsRunningCore(ECoreType.sing_box))
            {
                SpeedProxyDisplay = string.Format(ResUI.SpeedDisplayText, EInboundProtocol.mixed, Utils.HumanFy(update.ProxyUp), Utils.HumanFy(update.ProxyDown));
                SpeedDirectDisplay = string.Empty;
            }
            else
            {
                SpeedProxyDisplay = string.Format(ResUI.SpeedDisplayText, Global.ProxyTag, Utils.HumanFy(update.ProxyUp), Utils.HumanFy(update.ProxyDown));
                SpeedDirectDisplay = string.Format(ResUI.SpeedDisplayText, Global.DirectTag, Utils.HumanFy(update.DirectUp), Utils.HumanFy(update.DirectDown));
            }
        }
        catch
        {
        }
        await Task.CompletedTask;
    }

    #endregion UI
}
