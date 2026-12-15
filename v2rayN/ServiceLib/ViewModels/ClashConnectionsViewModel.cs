namespace ServiceLib.ViewModels;

public partial class ClashConnectionsViewModel : MyReactiveObject
{
    public ClashConnectionsViewModel()
    {
        _config = ConfigTextHandler.Config;
        AutoRefresh = _config.ClashUIItem.ConnectionsAutoRefresh;

        var canEditRemove = this.WhenAnyValue(
            x => x.SelectedSource,
            selectedSource => selectedSource?.Id?.IsNotEmpty() == true);

        this.WhenAnyValue(
                x => x.AutoRefresh)
            .Subscribe(_ => { _config.ClashUIItem.ConnectionsAutoRefresh = AutoRefresh; });
        ConnectionCloseCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await ClashConnectionClose(false);
        }, canEditRemove);

        ConnectionCloseAllCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            await ClashConnectionClose(true);
        });

        this.WhenAnyValue(x => x.HostFilter)
            .Throttle(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(filter =>
            {
                if (!string.IsNullOrEmpty(filter) || _lastConnections is not null)
                {
                    _ = RefreshConnections(_lastConnections);
                }
            });

        this.WhenActivated(disposables =>
        {
            var cancelDisposable = new CancellationDisposable();
            cancelDisposable.DisposeWith(disposables);
            var token = cancelDisposable.Token;

            Task.Run(() => GetClashConnectionsTask(token));
        });
    }

    public BulkObservableCollection<ClashConnectionModel> ConnectionItems { get; } = [];

    [Reactive] public partial ClashConnectionModel SelectedSource { get; set; }

    public ReactiveCommand<RxVoid, RxVoid> ConnectionCloseCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ConnectionCloseAllCmd { get; }

    /// <summary>Global filter: matches host, rule/chain and process path.</summary>
    [Reactive] public partial string HostFilter { get; set; }

    /// <summary>User-facing controller error; empty when the last refresh succeeded.</summary>
    [Reactive] public partial string ControllerError { get; set; } = string.Empty;

    private List<ConnectionItem>? _lastConnections;
    private readonly Dictionary<string, (ulong Upload, ulong Download, DateTime At)> _speedSamples = [];

    [Reactive] public partial bool AutoRefresh { get; set; }

    private async Task GetClashConnections()
    {
        var ret = await ClashApiManager.Instance.GetConnectionsResult();
        if (!ret.Success)
        {
            _lastConnections = null;
            var error = ret.Msg ?? "Mihomo controller недоступен";
            RxSchedulers.MainThreadScheduler.Schedule(() =>
            {
                _speedSamples.Clear();
                ControllerError = error;
                ConnectionItems.ReplaceRange([]);
                SelectedSource = null;
            });
            return;
        }

        var connections = (ret.Data as ClashConnections)?.connections;
        _lastConnections = connections;
        RxSchedulers.MainThreadScheduler.Schedule(() =>
        {
            ControllerError = string.Empty;
            _ = RefreshConnections(connections);
        });
    }

    public async Task RefreshConnections(List<ConnectionItem>? connections)
    {
        var dtNow = DateTime.Now;
        var lstModel = new List<ClashConnectionModel>();
        var seen = new HashSet<string>();
        // ReplaceRange resets the collection; keep the selected connection by Id
        // so the detail panel and close-one action survive the 2s refresh.
        var selectedId = SelectedSource?.Id;
        foreach (var item in connections ?? [])
        {
            if (item.metadata == null)
            {
                continue;
            }
            var meta = item.metadata;
            var dest = meta.host.IsNullOrEmpty() ? meta.destinationIP : meta.host;
            var hostSb = new StringBuilder();
            hostSb.Append(dest);
            hostSb.Append($":{meta.destinationPort}");
            if (!string.IsNullOrEmpty(meta.sniffHost) &&
                dest?.Equals(meta.sniffHost, StringComparison.OrdinalIgnoreCase) == false)
            {
                hostSb.Append($" ({meta.sniffHost})");
            }
            var host = hostSb.ToString();

            // Mihomo returns only the rule type in `rule` and the payload in
            // `rulePayload`; Format joins them and drops the redundant outer
            // parentheses of AND/OR/NOT/SubRules so the full matched rule is shown.
            var rule = ClashRuleFormatter.Format(item.rule, item.rulePayload);
            var ruleHint = ClashRuleFormatter.Hint(item.rule) ?? string.Empty;
            // Mihomo returns chains leaf-to-root; show them root-to-leaf like Clash Verge.
            var chainList = (item.chains ?? []).ToList();
            chainList.Reverse();
            var chains = string.Join(" / ", chainList);
            var process = string.IsNullOrWhiteSpace(meta.process)
                ? Path.GetFileName(meta.processPath ?? string.Empty)
                : meta.process;
            var processPath = meta.processPath ?? string.Empty;
            var sourcePort = meta.sourcePort.IsNullOrEmpty() ? "0" : meta.sourcePort;
            var source = $"{meta.sourceIP}:{sourcePort}";
            var destination = meta.destinationIP ?? string.Empty;
            var elapsed = dtNow - item.start;
            if (elapsed.TotalMilliseconds < 0)
            {
                elapsed = TimeSpan.FromMilliseconds(1);
            }
            var search = string.Join(' ', host, rule, chains, process, processPath, source, destination, meta.type, meta.network);
            if (HostFilter.IsNotEmpty() && !search.Contains(HostFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (uploadSpeed, downloadSpeed) = ComputeSpeeds(item.id, item.upload, item.download, dtNow);
            var model = new ClashConnectionModel
            {
                Id = item.id,
                Network = meta.network,
                Type = BuildConnectionType(meta.type, meta.network),
                Host = host,
                Upload = item.upload,
                Download = item.download,
                UploadTraffic = FormatBytes(item.upload),
                DownloadTraffic = FormatBytes(item.download),
                UploadSpeed = uploadSpeed,
                DownloadSpeed = downloadSpeed,
                Time = elapsed.TotalSeconds,
                Elapsed = elapsed.ToString(@"hh\:mm\:ss"),
                ElapsedText = FormatElapsed(elapsed),
                Rule = rule,
                RuleHint = ruleHint,
                Chains = chains,
                Process = process,
                ProcessPath = processPath,
                ProcessDetail = string.IsNullOrWhiteSpace(processPath) ? process : processPath,
                Source = source,
                Destination = destination,
                DestinationPort = meta.destinationPort,
            };
            seen.Add(item.id ?? string.Empty);
            lstModel.Add(model);
        }

        // Drop speed samples for closed connections.
        foreach (var stale in _speedSamples.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _speedSamples.Remove(stale);
        }

        ConnectionItems.ReplaceRange(lstModel);
        if (selectedId is not null)
        {
            SelectedSource = lstModel.FirstOrDefault(x => x.Id == selectedId);
        }
        await Task.CompletedTask;
    }

    private static string BuildConnectionType(string? type, string? network)
    {
        if (type.IsNullOrEmpty()) return network ?? string.Empty;
        if (network.IsNullOrEmpty()) return type;
        return $"{type}({network})";
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 5) return "только что";
        if (elapsed.TotalMinutes < 1) return $"{(int)elapsed.TotalSeconds} с назад";
        if (elapsed.TotalHours < 1) return $"{(int)elapsed.TotalMinutes} мин назад";
        if (elapsed.TotalDays < 1) return $"{(int)elapsed.TotalHours} ч назад";
        return $"{(int)elapsed.TotalDays} дн назад";
    }

    /// <summary>Mihomo does not expose per-connection speed; derive it from the delta between refreshes.</summary>
    private (string Upload, string Download) ComputeSpeeds(string? id, ulong upload, ulong download, DateTime now)
    {
        var key = id ?? string.Empty;
        var hasPrevious = _speedSamples.TryGetValue(key, out var previous);
        _speedSamples[key] = (upload, download, now);
        if (!hasPrevious)
        {
            return ("0 B/s", "0 B/s");
        }
        var seconds = (now - previous.At).TotalSeconds;
        if (seconds < 0.1)
        {
            return ("0 B/s", "0 B/s");
        }
        var upBytes = upload >= previous.Upload ? upload - previous.Upload : 0;
        var downBytes = download >= previous.Download ? download - previous.Download : 0;
        return ($"{FormatBytes((ulong)(upBytes / seconds))}/s", $"{FormatBytes((ulong)(downBytes / seconds))}/s");
    }

    private static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    public async Task ClashConnectionClose(bool all)
    {
        var id = string.Empty;
        if (!all)
        {
            var item = SelectedSource;
            if (string.IsNullOrEmpty(item?.Id))
            {
                return;
            }
            id = item.Id;
        }
        var ret = await ClashApiManager.Instance.CloseConnection(id);
        if (!ret.Success)
        {
            var message = ret.Msg ?? ResUI.OperationFailed;
            // Refresh what the controller still reports, then keep the failed
            // action visible even if the refresh itself succeeded.
            await GetClashConnections();
            RxSchedulers.MainThreadScheduler.Schedule(() => ControllerError = message);
            NoticeManager.Instance.Enqueue(message);
            return;
        }

        NoticeManager.Instance.Enqueue(ResUI.OperationSuccess);
        await GetClashConnections();
    }

    public async Task GetClashConnectionsTask(CancellationToken token = default)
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

                if (_config.ClashUIItem.ConnectionsRefreshInterval <= 0)
                {
                    continue;
                }

                if (numOfExecuted % _config.ClashUIItem.ConnectionsRefreshInterval != 0)
                {
                    continue;
                }
                await GetClashConnections();
            }
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
        catch (Exception ex)
        {
            Logging.SaveLog("GetClashConnectionsTask", ex);
        }
    }
}
