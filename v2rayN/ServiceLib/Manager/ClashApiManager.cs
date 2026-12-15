using System.Net.Http.Headers;

namespace ServiceLib.Manager;

public sealed class ClashApiManager
{
    private const string _tag = "ClashApiManager";
    private static readonly Lazy<ClashApiManager> instance = new(() => new());
    public static ClashApiManager Instance => instance.Value;

    private static string ApiUrl
        => $"{Global.HttpProtocol}{Global.Loopback}:{V2FluxHost.Current.ClashControllerPort ?? AppManager.Instance.StatePort2}";

    private static string? _controllerSecret;
    private const int MaxControllerErrorBodyLength = 240;
    private static readonly Regex SensitiveControllerValueRegex = new(
        """
        (?i)(?<prefix>["']?(?:authorization|private[_-]?key|secret[_-]?key|pre[_-]?shared[_-]?key|preshared[_-]?key|api[_-]?key|apikey|password|passwd|pass|secret|token|auth|short[_-]?id|shortid|uuid|user|username|cookie)["']?\s*[:=]\s*)(?<value>(?:Bearer|Basic)\s+\S+|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^\s,;}\]]+)
        """,
        RegexOptions.Compiled);
    private static readonly Regex BearerTokenRegex = new(
        // Only a credential-like value (8+ chars) so ordinary text such as
        // "missing bearer token" is not mistaken for a secret.
        @"(?i)\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.Compiled);
    private static readonly Regex UuidValueRegex = new(
        @"(?i)\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b",
        RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Base HTTP URL of the active controller (for WebSocket consumers).</summary>
    public static string ControllerBaseUrl => ApiUrl;

    /// <summary>Per-run bearer secret of the managed controller, if configured.</summary>
    public static string? ControllerSecret => _controllerSecret;

    /// <summary>
    /// Sets the per-run bearer secret for the Mihomo controller API. Null keeps
    /// the legacy unauthenticated behavior (used by stock sing-box/mihomo).
    /// </summary>
    public void SetControllerSecret(string? secret)
    {
        _controllerSecret = string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
    }

    private static HttpClient CreateClient()
    {
        var httpClient = HttpClientHelper.Instance.GetHttpClient(false);
        if (_controllerSecret is { Length: > 0 } secret)
        {
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        return httpClient;
    }

    private static HttpClient CreateControllerClient(string? controllerSecret, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        var httpClient = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(10),
        };
        if (!string.IsNullOrWhiteSpace(controllerSecret))
        {
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controllerSecret.Trim());
        }
        return httpClient;
    }

    /// <summary>
    /// Masks obvious secrets and truncates a controller error body before it is
    /// shown in the UI, written to logs or returned in RetResult.Msg.
    /// </summary>
    internal static string SanitizeControllerError(string? raw, string? controllerSecret = null)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var text = raw;
        if (!string.IsNullOrWhiteSpace(controllerSecret))
        {
            var secret = controllerSecret.Trim();
            if (secret.Length >= 4)
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        text = SensitiveControllerValueRegex.Replace(text, "${prefix}\"***\"");
        text = BearerTokenRegex.Replace(text, "***");
        text = UuidValueRegex.Replace(text, "***");

        var cleaned = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                cleaned.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                cleaned.Append(ch);
            }
        }

        var normalized = WhitespaceRegex.Replace(cleaned.ToString(), " ").Trim();
        if (normalized.Length > MaxControllerErrorBodyLength)
        {
            normalized = normalized[..(MaxControllerErrorBodyLength - 3)] + "...";
        }
        return normalized;
    }

    private static string BuildHttpFailureMessage(string action, int statusCode, string? rawBody, string? controllerSecret)
    {
        var detail = SanitizeControllerError(rawBody, controllerSecret);
        return detail.Length == 0
            ? $"{action} (HTTP {statusCode})"
            : $"{action} (HTTP {statusCode}): {detail}";
    }

    private static string BuildExceptionFailureMessage(string action, Exception ex, string? controllerSecret)
    {
        var detail = SanitizeControllerError(ex.Message, controllerSecret);
        return detail.Length == 0 ? action : $"{action}: {detail}";
    }

    private static async Task<string> BuildHttpFailureAsync(HttpResponseMessage response, string action, string? controllerSecret)
    {
        var body = await response.Content.ReadAsStringAsync();
        var message = BuildHttpFailureMessage(action, (int)response.StatusCode, body, controllerSecret);
        Logging.SaveLog($"{_tag}: {message}");
        return message;
    }

    private static async Task<RetResult> CreateHttpFailureResultAsync(HttpResponseMessage response, string action, string? controllerSecret)
        => new(false, await BuildHttpFailureAsync(response, action, controllerSecret), null);

    public async Task<ClashItem?> GetProxies()
        => (await GetProxiesAtAsync(ApiUrl, _controllerSecret, 3, TimeSpan.FromSeconds(2))).Data as ClashItem;

    public Task<RetResult> GetProxiesResult()
        => GetProxiesAtAsync(ApiUrl, _controllerSecret);

    internal static async Task<RetResult> GetProxiesAtAsync(string apiUrl, string? controllerSecret, int attempts = 1, TimeSpan? retryDelay = null)
    {
        const string action = "Mihomo controller недоступен";
        var baseUrl = apiUrl.TrimEnd('/');
        var retry = retryDelay ?? TimeSpan.FromSeconds(2);
        attempts = Math.Max(1, attempts);
        var lastError = $"{action}: нет ответа";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            string? attemptError = null;
            ClashProxies? clashProxies = null;
            ClashProviders? clashProviders = null;
            try
            {
                using var httpClient = CreateControllerClient(controllerSecret);
                var proxiesTask = httpClient.GetAsync($"{baseUrl}/proxies");
                var providersTask = httpClient.GetAsync($"{baseUrl}/providers/proxies");
                await Task.WhenAll(proxiesTask, providersTask);

                using var proxiesResponse = await proxiesTask;
                using var providersResponse = await providersTask;

                if (proxiesResponse.IsSuccessStatusCode)
                {
                    var body = await proxiesResponse.Content.ReadAsStringAsync();
                    clashProxies = JsonUtils.Deserialize<ClashProxies>(body);
                    if (clashProxies is null)
                    {
                        attemptError = $"{action}: некорректный ответ /proxies";
                    }
                }
                else
                {
                    attemptError = await BuildHttpFailureAsync(proxiesResponse, action, controllerSecret);
                }

                if (providersResponse.IsSuccessStatusCode)
                {
                    var body = await providersResponse.Content.ReadAsStringAsync();
                    clashProviders = JsonUtils.Deserialize<ClashProviders>(body);
                }
                else if (clashProxies is null)
                {
                    attemptError ??= await BuildHttpFailureAsync(providersResponse, action, controllerSecret);
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog(_tag, ex);
                attemptError = BuildExceptionFailureMessage(action, ex, controllerSecret);
            }

            if (clashProxies is null && clashProviders is null)
            {
                lastError = attemptError ?? lastError;
                if (attempt < attempts - 1)
                {
                    await Task.Delay(retry);
                }
                continue;
            }

            if (!string.IsNullOrEmpty(attemptError))
            {
                Logging.SaveLog($"{_tag}: partial proxy refresh: {attemptError}");
            }

            var item = new ClashItem();
            if (clashProxies?.proxies is { Count: > 0 } proxies)
            {
                item = item with { Proxies = proxies };
            }
            if (clashProviders?.providers is { Count: > 0 } providers)
            {
                foreach (var provider in providers)
                {
                    foreach (var proxy in provider.Value.proxies ?? [])
                    {
                        if (string.IsNullOrEmpty(proxy.name)
                            || !item.Proxies.TryAdd(proxy.name, proxy))
                        {
                            continue;
                        }
                        item.ProviderIndexMap.Add(proxy.name, provider.Key);
                    }
                }
            }
            return new RetResult(true, null, item);
        }

        return new RetResult(false, lastError, null);
    }

    public async Task<int> TestDelay(string name, ClashItem? clashItem)
    {
        if (clashItem?.ProviderIndexMap.TryGetValue(name, out var providerName) == true)
        {
            return await TestProviderProxyDelay(name, providerName);
        }
        return await TestProxyDelay(name);
    }

    private async Task<int> TestProxyDelay(string name)
    {
        var url = $"{ApiUrl}/proxies/{Utils.UrlEncode(name)}/delay?timeout=10000&url=" +
                  Utils.UrlEncode(ConfigTextHandler.Config.SpeedTestItem.SpeedPingTestUrl);
        return await SendTestRequest(url);
    }

    private async Task<int> TestProviderProxyDelay(string name, string providerName)
    {
        var url =
            $"{ApiUrl}/providers/proxies/{Utils.UrlEncode(providerName)}/{Utils.UrlEncode(name)}/healthcheck?timeout=10000&url=" +
            Utils.UrlEncode(ConfigTextHandler.Config.SpeedTestItem.SpeedPingTestUrl);
        return await SendTestRequest(url);
    }

    private async Task<int> SendTestRequest(string url)
    {
        try
        {
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var jsonObject = JsonUtils.ParseJson(result) as JsonObject;
            return jsonObject?["delay"] is { } n && n.GetValueKind() == JsonValueKind.Number &&
                   n.GetValue<JsonElement>().TryGetInt32(out var v)
                ? v
                : -1;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        return -1;
    }

    public Task<RetResult> SetActiveProxy(string groupName, string nodeName)
        => SetActiveProxyAtAsync(ApiUrl, _controllerSecret, groupName, nodeName);

    internal static async Task<RetResult> SetActiveProxyAtAsync(string apiUrl, string? controllerSecret, string groupName, string nodeName)
    {
        const string action = "Не удалось переключить прокси";
        try
        {
            using var httpClient = CreateControllerClient(controllerSecret);
            var url = $"{apiUrl.TrimEnd('/')}/proxies/{Utils.UrlEncode(groupName)}";
            var jsonObject = new JsonObject
            {
                ["name"] = nodeName,
            };
            var jsonString = JsonUtils.Serialize(jsonObject);
            using var content = new StringContent(jsonString, Encoding.UTF8, "application/json");
            using var response = await httpClient.PutAsync(url, content);
            if (response.IsSuccessStatusCode)
            {
                return new RetResult(true, null, null);
            }
            return await CreateHttpFailureResultAsync(response, action, controllerSecret);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new RetResult(false, BuildExceptionFailureMessage(action, ex, controllerSecret), null);
        }
    }

    public Task<RetResult> UpdateClashMode(string mode)
        => UpdateClashModeAtAsync(ApiUrl, _controllerSecret, mode);

    internal static Task<RetResult> UpdateClashModeAtAsync(string apiUrl, string? controllerSecret, string mode)
        => UpdateConfigAtAsync(apiUrl, controllerSecret,
            new JsonObject { ["mode"] = mode },
            "Не удалось изменить режим Mihomo");

    /// <summary>
    /// Hot-reloads the Mihomo configuration (rules, proxies, mode) through the
    /// controller API. The running process and TUN listener are kept; an invalid
    /// payload is rejected by Mihomo and the previous configuration stays active.
    /// </summary>
    public Task<RetResult> ReloadConfig(string payload, bool force = true)
        => ReloadConfigAtAsync(ApiUrl, _controllerSecret, payload, force);

    internal static async Task<RetResult> ReloadConfigAtAsync(string apiUrl, string? controllerSecret, string payload, bool force = true)
    {
        try
        {
            var url = $"{apiUrl}/configs?force={(force ? "true" : "false")}";
            // Local controller: talk directly to loopback without the global
            // download handler (which may be uninitialized in tests/headless)
            // and bound the call so a stuck controller cannot freeze the UI.
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            };
            // Mihomo can take longer than 10 s on Windows to parse/apply a new
            // full config while TUN is active; a shorter bound caused false
            // "reload failed" rollbacks during profile hot-switches.
            using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            if (!string.IsNullOrWhiteSpace(controllerSecret))
            {
                httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", controllerSecret.Trim());
            }
            var jsonObject = new JsonObject
            {
                ["payload"] = payload,
            };
            var jsonString = JsonUtils.Serialize(jsonObject);
            var content = new StringContent(jsonString, Encoding.UTF8, "application/json");
            using var response = await httpClient.PutAsync(url, content);
            if (response.IsSuccessStatusCode)
            {
                return new RetResult(true, "Mihomo configuration reloaded.", null);
            }
            var body = await response.Content.ReadAsStringAsync();
            var message = BuildHttpFailureMessage("Mihomo отклонил новую конфигурацию", (int)response.StatusCode, body, controllerSecret);
            Logging.SaveLog($"{_tag}: {message}");
            return new RetResult(false, message, null);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new RetResult(false, BuildExceptionFailureMessage("Не удалось перезагрузить конфигурацию Mihomo", ex, controllerSecret), null);
        }
    }

    public Task<RetResult> UpdateConfig(JsonObject jsonObject)
        => UpdateConfigAtAsync(ApiUrl, _controllerSecret, jsonObject, "Не удалось обновить конфигурацию Mihomo");

    internal static async Task<RetResult> UpdateConfigAtAsync(string apiUrl, string? controllerSecret, JsonObject jsonObject, string action = "Не удалось обновить конфигурацию Mihomo")
    {
        try
        {
            using var httpClient = CreateControllerClient(controllerSecret);
            var jsonString = JsonUtils.Serialize(jsonObject);
            using var byteContent = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonString));
            byteContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await httpClient.PatchAsync($"{apiUrl.TrimEnd('/')}/configs", byteContent);
            if (response.IsSuccessStatusCode)
            {
                return new RetResult(true, null, null);
            }
            return await CreateHttpFailureResultAsync(response, action, controllerSecret);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new RetResult(false, BuildExceptionFailureMessage(action, ex, controllerSecret), null);
        }
    }

    public async Task<List<string>> GetClashModes()
    {
        var jsonNode = await GetConfig();
        if ((jsonNode?["mode-list"] ?? jsonNode?["modes"]) is not JsonArray { Count: > 0 } modesArray)
        {
            return [];
        }
        var modes = new List<string>();
        foreach (var mode in modesArray)
        {
            if (mode is JsonValue jsonValue && jsonValue.GetValueKind() == JsonValueKind.String)
            {
                modes.Add(jsonValue.GetValue<string>());
            }
        }
        return modes;
    }

    public async Task<string?> GetClashMode()
    {
        var jsonNode = await GetConfig();
        if (jsonNode["mode"] is not JsonValue jsonValue || jsonValue.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }
        return jsonValue.GetValue<string>();
    }

    public async Task<JsonObject> GetConfig()
    {
        try
        {
            var url = $"{ApiUrl}/configs";
            using var httpClient = CreateClient();
            var result = await httpClient.GetStringAsync(url);
            var jsonNode = JsonUtils.ParseJson(result);
            if (jsonNode is not JsonObject jsonObject)
            {
                return new JsonObject();
            }
            return jsonObject;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
        return new JsonObject();
    }

    public async Task<ClashConnections?> GetConnections()
        => (await GetConnectionsResult()).Data as ClashConnections;

    public Task<RetResult> GetConnectionsResult()
        => GetConnectionsAtAsync(ApiUrl, _controllerSecret);

    internal static async Task<RetResult> GetConnectionsAtAsync(string apiUrl, string? controllerSecret)
    {
        const string action = "Mihomo controller недоступен";
        try
        {
            using var httpClient = CreateControllerClient(controllerSecret);
            using var response = await httpClient.GetAsync($"{apiUrl.TrimEnd('/')}/connections");
            if (!response.IsSuccessStatusCode)
            {
                return await CreateHttpFailureResultAsync(response, action, controllerSecret);
            }
            var result = await response.Content.ReadAsStringAsync();
            var clashConnections = JsonUtils.Deserialize<ClashConnections>(result);
            if (clashConnections is null)
            {
                return new RetResult(false, $"{action}: некорректный ответ /connections", null);
            }
            return new RetResult(true, null, clashConnections);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new RetResult(false, BuildExceptionFailureMessage(action, ex, controllerSecret), null);
        }
    }

    public Task<RetResult> CloseConnection(string id)
        => CloseConnectionAtAsync(ApiUrl, _controllerSecret, id);

    internal static async Task<RetResult> CloseConnectionAtAsync(string apiUrl, string? controllerSecret, string? id)
    {
        var closeAll = string.IsNullOrWhiteSpace(id);
        var action = closeAll ? "Не удалось закрыть все соединения" : "Не удалось закрыть соединение";
        var baseUrl = apiUrl.TrimEnd('/');
        // Closing everything is DELETE /connections; a single connection is
        // DELETE /connections/{id}. An empty id must never produce /connections/.
        var url = closeAll ? $"{baseUrl}/connections" : $"{baseUrl}/connections/{Utils.UrlEncode(id!.Trim())}";
        try
        {
            using var httpClient = CreateControllerClient(controllerSecret);
            using var response = await httpClient.DeleteAsync(url);
            if (response.IsSuccessStatusCode)
            {
                return new RetResult(true, null, null);
            }
            return await CreateHttpFailureResultAsync(response, action, controllerSecret);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new RetResult(false, BuildExceptionFailureMessage(action, ex, controllerSecret), null);
        }
    }
}
