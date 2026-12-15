using ServiceLib.V2FlashL;

namespace ServiceLib.Handler;

public class SubscriptionHandler(
    Config config,
    bool blProxy,
    Func<bool, string, Task> updateFunc)
{
    private readonly Config _config = config;
    private readonly bool _blProxy = blProxy;

    public async Task<bool> UpdateProcess(string subId)
    {
        return await UpdateProcess(subId.IsNullOrEmpty() ? [] : [subId]);
    }

    public async Task<bool> UpdateProcess(List<string> subIds)
    {
        await updateFunc?.Invoke(false, ResUI.MsgUpdateSubscriptionStart);
        var subItem = await ConfigDbQuery.SubscriptionSubItems();
        subIds = subIds?.Where(id => id.IsNotEmpty()).Distinct().ToList() ?? [];
        if (subIds is { Count: > 0 })
        {
            subItem = subItem?.Where(t => subIds.Contains(t.Id)).ToList();
        }

        if (subItem is not { Count: > 0 })
        {
            await updateFunc?.Invoke(false, ResUI.MsgNoValidSubscription);
            return false;
        }

        await ConfigTextHandler.ResetDefaultServer();
        var successCount = 0;
        foreach (var item in subItem)
        {
            try
            {
                if (!IsValidSubscription(item))
                {
                    continue;
                }

                var hashCode = $"{item.Remarks}->";
                if (!item.Enabled)
                {
                    await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgSkipSubscriptionUpdate}");
                    continue;
                }

                using var processor = new SubscriptionHandlerProcessor(this, item);
                await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgStartGettingSubscriptions}");

                // Get all subscription content (main subscription + additional subscriptions)
                var result = await processor.DownloadAllSubscriptions();

                // Process download result
                var imported = await ProcessDownloadResult(item.Id, result, hashCode);
                if (imported)
                {
                    successCount++;
                }
                ManagedSubscriptionDownload.NotifyFallback(processor.UsedFallback, imported,
                    NoticeManager.Instance.SendMessageAndEnqueue);

                await updateFunc?.Invoke(false, "-------------------------------------------------------");
            }
            catch (Exception ex)
            {
                var hashCode = $"{item.Remarks}->";
                Logging.SaveLog($"UpdateSubscriptionFailed: {ex.GetType().Name}");
                await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgFailedImportSubscription}");
                await updateFunc?.Invoke(false, "-------------------------------------------------------");
            }
        }

        var success = successCount > 0;
        await updateFunc?.Invoke(success, $"{ResUI.MsgUpdateSubscriptionEnd}");
        return success;
    }

    private bool IsValidSubscription(SubItem item)
    {
        var id = item.Id.TrimEx();
        var url = item.Url.TrimEx();

        if (!item.IsSubscription() || id.IsNullOrEmpty())
        {
            return false;
        }

        if (!url.StartsWith(Global.HttpsProtocol) && !url.StartsWith(Global.HttpProtocol))
        {
            return false;
        }

        return true;
    }

    private async Task<bool> ProcessDownloadResult(string id, string result, string hashCode)
    {
        if (result.IsNullOrEmpty())
        {
            await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgSubscriptionDecodingFailed}");
            return false;
        }

        await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgGetSubscriptionSuccessfully}");

        await updateFunc?.Invoke(false, $"{hashCode}{ResUI.MsgStartParsingSubscription}");

        // Add servers to configuration
        var ret = await ConfigDbHandler.AddBatchServers(result, id, true);
        if (ret <= 0)
        {
            Logging.SaveLog($"FailedImportSubscription: length={result.Length}, code={ret}");
        }

        // Update completion message
        await updateFunc?.Invoke(false, ret > 0
            ? $"{hashCode}{ResUI.MsgUpdateSubscriptionEnd}"
            : $"{hashCode}{ResUI.MsgFailedImportSubscription}");

        return ret > 0;
    }

    private class SubscriptionHandlerProcessor : IDisposable
    {
        private readonly Dictionary<string, DownloadService> _downloadServices = new(StringComparer.Ordinal);
        private readonly SubscriptionHandler _handler;
        private readonly SubItem _item;
        public bool UsedFallback { get; private set; }

        public SubscriptionHandlerProcessor(SubscriptionHandler handler, SubItem item)
        {
            _handler = handler;
            _item = item;
        }

        private DownloadService CreateDownloadHandler(string userAgent)
        {
            if (!HttpRequestHeadersHelper.TryParse(_item.RequestHeaders, out var requestHeaders))
            {
                throw new FormatException(ResUI.SubRequestHeadersInvalid);
            }

            // Managed negotiation owns the User-Agent even if a custom header was saved.
            if (_item.PreSocksPort == V2FlashLConstants.PreSocksSentinel)
            {
                requestHeaders.Remove("User-Agent");
            }
            var handler = HttpClientHelper.Instance.CreateFallbackHandler(_handler._blProxy, new());
            var headersHandler = HttpRequestHeadersHelper.CreateHandler(handler, userAgent, "*/*", requestHeaders);
            return new DownloadService { Handler = headersHandler, DisposeHandler = true };
        }

        private async Task<string> DownloadSubscriptionContent(string url)
        {
            var userAgent = _item.UserAgent.IsNullOrEmpty() ? V2FlashLConstants.UserAgentV2RayN : _item.UserAgent;
            var result = await ManagedSubscriptionDownload.Download(url,
                _item.PreSocksPort == V2FlashLConstants.PreSocksSentinel, userAgent, DownloadWithAgent);
            UsedFallback |= result.UsedFallback;
            return result.Content;

            async Task<string> DownloadWithAgent(string address, string agent)
            {
                if (!_downloadServices.TryGetValue(agent, out var service))
                {
                    service = CreateDownloadHandler(agent);
                    _downloadServices.Add(agent, service);
                }
                return await service.TryDownloadString(address);
            }
        }

        public async Task<string> DownloadAllSubscriptions()
        {
            // Download main subscription content
            var result = await DownloadMainSubscription();

            if (_item.PreSocksPort == V2FlashLConstants.PreSocksSentinel)
            {
                // Managed feeds are JSON documents, not newline-delimited lists. Validate each
                // response independently and do not replace the subscription on a partial refresh.
                if (_item.MoreUrl.TrimEx().IsNullOrEmpty())
                {
                    return result;
                }
                return await CombineManagedSubscriptions(result);
            }

            // Process additional subscription links (if any)
            if (_item.ConvertTarget.IsNullOrEmpty() && _item.MoreUrl.TrimEx().IsNotEmpty())
            {
                result = await DownloadAdditionalSubscriptions(result);
            }

            return result;
        }

        private async Task<string> CombineManagedSubscriptions(string mainResult)
        {
            var configs = new JsonArray();
            if (!TryAdd(mainResult))
            {
                return string.Empty;
            }
            foreach (var url in _item.MoreUrl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var result = await DownloadSubscriptionContent(Utils.GetPunycode(url));
                if (!TryAdd(result))
                {
                    return string.Empty;
                }
            }
            return configs.ToJsonString();

            bool TryAdd(string result)
            {
                var parsed = V2rayFmt.ParseManagedSubscription(result);
                foreach (var config in parsed)
                {
                    configs.Add(config.DeepClone());
                }
                return parsed.Count > 0;
            }
        }

        private async Task<string> DownloadMainSubscription()
        {
            // Prepare subscription URL and download directly
            var url = Utils.GetPunycode(_item.Url.TrimEx());

            // Managed subscriptions require the provider's raw Xray JSON.
            if (_item.PreSocksPort != V2FlashLConstants.PreSocksSentinel && _item.ConvertTarget.IsNotEmpty())
            {
                var subConvertUrl = _handler._config.GuiItem.SubConvertUrl.IsNullOrEmpty()
                    ? Global.SubConvertUrls.FirstOrDefault()
                    : _handler._config.GuiItem.SubConvertUrl;

                url = string.Format(subConvertUrl!, Utils.UrlEncode(url));

                if (!url.Contains("target="))
                {
                    url += $"&target={_item.ConvertTarget}";
                }

                if (!url.Contains("config="))
                {
                    url += $"&config={Global.SubConvertConfig.FirstOrDefault()}";
                }
            }

            // Download and return result directly
            return await DownloadSubscriptionContent(url);
        }

        private async Task<string> DownloadAdditionalSubscriptions(string mainResult)
        {
            var result = mainResult;

            // If main subscription result is Base64 encoded, decode it first
            if (result.IsNotEmpty() && Utils.IsBase64String(result))
            {
                result = Utils.Base64Decode(result);
            }

            // Process additional URL list
            var lstUrl = _item.MoreUrl.TrimEx().Split(",") ?? [];
            foreach (var it in lstUrl)
            {
                var url2 = Utils.GetPunycode(it);
                if (url2.IsNullOrEmpty())
                {
                    continue;
                }

                var additionalResult = await DownloadSubscriptionContent(url2);

                if (additionalResult.IsNotEmpty())
                {
                    // Process additional subscription results, add to main result
                    if (Utils.IsBase64String(additionalResult))
                    {
                        result += Environment.NewLine + Utils.Base64Decode(additionalResult);
                    }
                    else
                    {
                        result += Environment.NewLine + additionalResult;
                    }
                }
            }

            return result;
        }

        public void Dispose()
        {
            foreach (var downloadService in _downloadServices.Values)
            {
                downloadService.Dispose();
            }
        }
    }
}
