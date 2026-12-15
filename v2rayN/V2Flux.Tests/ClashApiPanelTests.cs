using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using ReactiveUI.Builder;
using ServiceLib.Events;
using ServiceLib.Handler.Data;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Dto;
using ServiceLib.Models.Entities;
using ServiceLib.Resx;
using ServiceLib.V2Flux;
using ServiceLib.ViewModels;

namespace V2Flux.Tests;

/// <summary>
/// PAN-2/PAN-3/PAN-5: controller mutations must report HTTP status, the panel
/// must not claim success on failure, and an unavailable controller must be
/// visible instead of leaving stale rows; error bodies are masked and bounded.
/// </summary>
[NotInParallel]
public class ClashApiPanelTests
{
    static ClashApiPanelTests()
    {
        RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();
    }

    // ── Manager: CloseConnection (DELETE) ──────────────────────────────────

    [Test]
    public async Task CloseSingleConnectionDeletesByIdAndAccepts204()
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections/conn-1", 204);

        var result = await ClashApiManager.CloseConnectionAtAsync(controller.BaseUrl, "s3cret", "conn-1");

        var request = await controller.WaitForRequestAsync(0);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(request.Method).IsEqualTo("DELETE");
        await Assert.That(request.Path).IsEqualTo("/connections/conn-1");
        await Assert.That(request.Authorization).IsEqualTo("Bearer s3cret");
    }

    [Test]
    public async Task CloseAllConnectionsDeletesCollectionPathWithoutTrailingSlash()
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections", 200);

        var result = await ClashApiManager.CloseConnectionAtAsync(controller.BaseUrl, null, "");

        var request = await controller.WaitForRequestAsync(0);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(request.Method).IsEqualTo("DELETE");
        await Assert.That(request.Path).IsEqualTo("/connections");
        await Assert.That(request.Authorization).IsNull();
    }

    [Test]
    [Arguments(401, "unauthorized")]
    [Arguments(500, "controller down")]
    public async Task CloseFailuresReturnStatusAndDoNotReportSuccess(int status, string body)
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections/conn-1", status, $"{{\"message\":\"{body}\"}}");

        var result = await ClashApiManager.CloseConnectionAtAsync(controller.BaseUrl, null, "conn-1");

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains(status.ToString()).And.Contains(body);
    }

    [Test]
    public async Task CloseAllFailureReturnsStatusAndBody()
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections", 401, "{\"message\":\"missing bearer token\"}");

        var result = await ClashApiManager.CloseConnectionAtAsync(controller.BaseUrl, null, "   ");

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains("401").And.Contains("missing bearer token");
    }

    // ── Manager: SetActiveProxy (PUT) ──────────────────────────────────────

    [Test]
    public async Task SetActiveProxyPutsNodeAndAccepts204()
    {
        await using var controller = LocalController.Start()
            .Map("PUT", "/proxies/GLOBAL", 204);

        var result = await ClashApiManager.SetActiveProxyAtAsync(controller.BaseUrl, "s3cret", "GLOBAL", "node-a");

        var request = await controller.WaitForRequestAsync(0);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(request.Method).IsEqualTo("PUT");
        await Assert.That(request.Path).IsEqualTo("/proxies/GLOBAL");
        await Assert.That(request.Authorization).IsEqualTo("Bearer s3cret");
        await Assert.That(JsonNode.Parse(request.Body)!["name"]!.GetValue<string>()).IsEqualTo("node-a");
    }

    [Test]
    [Arguments(401, "unauthorized")]
    [Arguments(500, "selector failed")]
    public async Task SetActiveProxyFailuresReturnStatusAndBody(int status, string body)
    {
        await using var controller = LocalController.Start()
            .Map("PUT", "/proxies/GLOBAL", status, $"{{\"message\":\"{body}\"}}");

        var result = await ClashApiManager.SetActiveProxyAtAsync(controller.BaseUrl, null, "GLOBAL", "node-a");

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains(status.ToString()).And.Contains(body);
    }

    // ── Manager: UpdateConfig / UpdateClashMode (PATCH) ────────────────────

    [Test]
    [Arguments(200)]
    [Arguments(204)]
    public async Task UpdateClashModePatchesConfigAndAcceptsSuccessStatus(int status)
    {
        await using var controller = LocalController.Start()
            .Map("PATCH", "/configs", status);

        var result = await ClashApiManager.UpdateClashModeAtAsync(controller.BaseUrl, "s3cret", "Global");

        var request = await controller.WaitForRequestAsync(0);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(request.Method).IsEqualTo("PATCH");
        await Assert.That(request.Path).IsEqualTo("/configs");
        await Assert.That(request.Authorization).IsEqualTo("Bearer s3cret");
        await Assert.That(JsonNode.Parse(request.Body)!["mode"]!.GetValue<string>()).IsEqualTo("Global");
    }

    [Test]
    [Arguments(401, "unauthorized")]
    [Arguments(500, "config rejected")]
    public async Task UpdateConfigFailuresReturnStatusAndBody(int status, string body)
    {
        await using var controller = LocalController.Start()
            .Map("PATCH", "/configs", status, $"{{\"message\":\"{body}\"}}");

        var result = await ClashApiManager.UpdateConfigAtAsync(controller.BaseUrl, null, new JsonObject { ["mode"] = "Rule" });

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains(status.ToString()).And.Contains(body);
    }

    // ── Error body sanitizer ───────────────────────────────────────────────

    [Test]
    public async Task SanitizerMasksSecretsStripsControlsAndTruncates()
    {
        const string secret = "controller-secret-xyz";
        var raw = "proxy not found\n\u0007 password=hunter2 \"token\":\"tok-abc123\" " +
                  "Authorization: Bearer top-secret-token uuid=11111111-1111-1111-1111-111111111111 " +
                  "secret=s3cr3t " + secret + " " + new string('x', 500);

        var sanitized = ClashApiManager.SanitizeControllerError(raw, secret);

        await Assert.That(sanitized).Contains("proxy not found");
        await Assert.That(sanitized).DoesNotContain("hunter2");
        await Assert.That(sanitized).DoesNotContain("tok-abc123");
        await Assert.That(sanitized).DoesNotContain("top-secret-token");
        await Assert.That(sanitized).DoesNotContain("11111111-1111-1111-1111-111111111111");
        await Assert.That(sanitized).DoesNotContain("s3cr3t");
        await Assert.That(sanitized).DoesNotContain(secret);
        await Assert.That(sanitized.Any(char.IsControl)).IsFalse();
        await Assert.That(sanitized.Length <= 300).IsTrue();
        await Assert.That(sanitized.EndsWith("...", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task HttpErrorBodyIsSanitizedBeforeReachingResult()
    {
        const string secret = "controller-secret-xyz";
        const string canary = "uuid=11111111-1111-1111-1111-111111111111 \"password\":\"hunter2\" " +
                              "Authorization: Bearer top-secret-token " + secret;
        await using var controller = LocalController.Start()
            .Map("PATCH", "/configs", 500, $"{{\"message\":\"proxy not found\",{canary}}}");

        var result = await ClashApiManager.UpdateConfigAtAsync(controller.BaseUrl, secret, new JsonObject { ["mode"] = "Rule" });

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains("500").And.Contains("proxy not found");
        await Assert.That(result.Msg!).DoesNotContain("hunter2");
        await Assert.That(result.Msg!).DoesNotContain("top-secret-token");
        await Assert.That(result.Msg!).DoesNotContain("11111111-1111-1111-1111-111111111111");
        await Assert.That(result.Msg!).DoesNotContain(secret);
    }

    [Test]
    public async Task ReloadFailureStillKeepsProxyNotFoundAndMasksSecrets()
    {
        await using var controller = LocalController.Start()
            .Map("PUT", "/configs?force=true", 400,
                "{\"message\":\"proxy not found\",\"token\":\"reload-token\"}");

        var result = await ClashApiManager.ReloadConfigAtAsync(controller.BaseUrl, null, "rules: []\n");

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains("400").And.Contains("proxy not found");
        await Assert.That(result.Msg!).DoesNotContain("reload-token");
    }

    // ── Connections VM: PAN-2/PAN-5 ────────────────────────────────────────

    [Test]
    public async Task ConnectionsPanelShowsControllerErrorAndClearsStaleDataThenRecovers()
    {
        await using var controller = LocalController.Start()
            .Map("GET", "/connections", 503, "{\"message\":\"controller down\"}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashConnectionsViewModel();

        await vm.RefreshConnections([SampleConnection("stale", "stale.test")]);
        vm.SelectedSource = vm.ConnectionItems.Single();
        await Assert.That(vm.ConnectionItems).Count().IsEqualTo(1);

        await InvokeAsync(vm, "GetClashConnections");
        await WaitUntilAsync(() => vm.ControllerError.Length > 0 && vm.ConnectionItems.Count == 0 && vm.SelectedSource is null);

        await Assert.That(vm.ControllerError).Contains("503").And.Contains("controller down");
        await Assert.That(vm.ConnectionItems).Count().IsEqualTo(0);
        await Assert.That(vm.SelectedSource).IsNull();

        controller.Map("GET", "/connections", 200,
            "{\"connections\":[{\"id\":\"fresh\",\"metadata\":{\"host\":\"fresh.test\",\"network\":\"tcp\",\"type\":\"HTTP\",\"sourceIP\":\"127.0.0.1\",\"sourcePort\":\"50001\",\"destinationIP\":\"203.0.113.11\",\"destinationPort\":\"443\"},\"start\":\"2026-12-16T00:00:00Z\",\"chains\":[\"DIRECT\"],\"rule\":\"Match\",\"rulePayload\":\"\"}]}");

        await InvokeAsync(vm, "GetClashConnections");
        await WaitUntilAsync(() => vm.ControllerError.Length == 0 && vm.ConnectionItems.Count == 1);

        await Assert.That(vm.ConnectionItems.Single().Host).Contains("fresh.test");
        await Assert.That(vm.ControllerError).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task CloseAllFailureDoesNotClaimSuccessAndKeepsErrorVisible()
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections", 500, "{\"message\":\"controller down\"}")
            .Map("GET", "/connections", 500, "{\"message\":\"controller down\"}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashConnectionsViewModel();

        await vm.ClashConnectionClose(true);

        var delete = await controller.WaitForRequestAsync(0);
        await WaitUntilAsync(() => scope.Notices.Any(n => n.Contains("500", StringComparison.Ordinal)));
        await WaitUntilAsync(() => vm.ControllerError.Length > 0);

        await Assert.That(delete.Method).IsEqualTo("DELETE");
        await Assert.That(delete.Path).IsEqualTo("/connections");
        await Assert.That(scope.Notices.Any(n => n == ResUI.OperationSuccess)).IsFalse();
        await Assert.That(vm.ControllerError).Contains("500").And.Contains("controller down");
        await Assert.That(vm.ConnectionItems).Count().IsEqualTo(0);
    }

    [Test]
    public async Task CloseSingleSuccessReportsSuccessAndRefreshesList()
    {
        await using var controller = LocalController.Start()
            .Map("DELETE", "/connections/conn-1", 204)
            .Map("GET", "/connections", 200,
                "{\"connections\":[{\"id\":\"conn-2\",\"metadata\":{\"host\":\"remaining.test\",\"network\":\"tcp\",\"type\":\"HTTP\",\"sourceIP\":\"127.0.0.1\",\"sourcePort\":\"50002\",\"destinationIP\":\"203.0.113.12\",\"destinationPort\":\"443\"},\"start\":\"2026-12-16T00:00:00Z\",\"chains\":[\"DIRECT\"],\"rule\":\"Match\",\"rulePayload\":\"\"}]}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashConnectionsViewModel
        {
            SelectedSource = new ClashConnectionModel { Id = "conn-1" },
        };

        await vm.ClashConnectionClose(false);

        var delete = await controller.WaitForRequestAsync(0);
        await WaitUntilAsync(() => scope.Notices.Any(n => n == ResUI.OperationSuccess));
        await WaitUntilAsync(() => vm.ConnectionItems.Count == 1);

        await Assert.That(delete.Method).IsEqualTo("DELETE");
        await Assert.That(delete.Path).IsEqualTo("/connections/conn-1");
        await Assert.That(vm.ConnectionItems.Single().Host).Contains("remaining.test");
        await Assert.That(vm.ControllerError).IsEqualTo(string.Empty);
    }

    // ── Proxies VM: PAN-3/PAN-5 ────────────────────────────────────────────

    [Test]
    public async Task ProxiesPanelShowsControllerErrorAndClearsStaleDataThenRecovers()
    {
        await using var controller = LocalController.Start()
            .Map("GET", "/proxies", 200, ProxiesJson)
            .Map("GET", "/providers/proxies", 200, "{\"providers\":{}}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashProxiesViewModel();

        await InvokeAsync(vm, "GetClashProxies");
        await WaitUntilAsync(() => vm.ProxyGroups.Count > 0 && vm.SelectedGroup is not null);

        await Assert.That(vm.ControllerError).IsEqualTo(string.Empty);
        await Assert.That(vm.ProxyGroups.Any(g => g.Name == "GLOBAL")).IsTrue();

        controller.Map("GET", "/proxies", 500, "{\"message\":\"controller down\"}")
            .Map("GET", "/providers/proxies", 500, "{\"message\":\"controller down\"}");

        await InvokeAsync(vm, "GetClashProxies");
        await WaitUntilAsync(() => vm.ControllerError.Length > 0 && vm.ProxyGroups.Count == 0
            && vm.ProxyDetails.Count == 0 && vm.SelectedGroup is null && vm.SelectedDetail is null);

        await Assert.That(vm.ControllerError).Contains("500").And.Contains("controller down");

        controller.Map("GET", "/proxies", 200, ProxiesJson)
            .Map("GET", "/providers/proxies", 200, "{\"providers\":{}}");

        await InvokeAsync(vm, "GetClashProxies");
        await WaitUntilAsync(() => vm.ControllerError.Length == 0 && vm.ProxyGroups.Count > 0);

        await Assert.That(vm.ProxyGroups.Any(g => g.Name == "GLOBAL")).IsTrue();
    }

    [Test]
    public async Task SetActiveProxyFailureDoesNotClaimSuccess()
    {
        await using var controller = LocalController.Start()
            .Map("PUT", "/proxies/GLOBAL", 500, "{\"message\":\"selector failed\"}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashProxiesViewModel();
        PrepareProxySelection(vm);

        await vm.SetActiveProxy();

        var put = await controller.WaitForRequestAsync(0);
        await WaitUntilAsync(() => scope.Notices.Any(n => n.Contains("500", StringComparison.Ordinal)));
        await WaitUntilAsync(() => vm.ControllerError.Length > 0);

        await Assert.That(put.Method).IsEqualTo("PUT");
        await Assert.That(put.Path).IsEqualTo("/proxies/GLOBAL");
        await Assert.That(scope.Notices.Any(n => n == ResUI.OperationSuccess)).IsFalse();
        await Assert.That(vm.ControllerError).Contains("500").And.Contains("selector failed");
        await Assert.That(controller.Requests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task SetRuleModeFailureIsSurfacedWithoutSuccess()
    {
        await using var controller = LocalController.Start()
            .Map("PATCH", "/configs", 500, "{\"message\":\"mode rejected\"}");
        using var scope = VmTestScope.Create(controller);
        var vm = new ClashProxiesViewModel { BlShowRuleMode = true };

        await InvokeAsync(vm, "SetRuleMode", "Global");

        var patch = await controller.WaitForRequestAsync(0);
        await WaitUntilAsync(() => scope.Notices.Any(n => n.Contains("500", StringComparison.Ordinal)));
        await WaitUntilAsync(() => vm.ControllerError.Length > 0);

        await Assert.That(patch.Method).IsEqualTo("PATCH");
        await Assert.That(patch.Path).IsEqualTo("/configs");
        await Assert.That(scope.Notices.Any(n => n == ResUI.OperationSuccess)).IsFalse();
        await Assert.That(vm.ControllerError).Contains("500").And.Contains("mode rejected");
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private const string ProxiesJson = """
    {"proxies":{"GLOBAL":{"name":"GLOBAL","type":"Selector","now":"node-a","all":["node-a","node-b"]},"node-a":{"name":"node-a","type":"Shadowsocks"},"node-b":{"name":"node-b","type":"Shadowsocks"}}}
    """;

    private static void PrepareProxySelection(ClashProxiesViewModel vm)
    {
        var item = new ClashItem
        {
            Proxies = new Dictionary<string, ClashProxy>
            {
                ["GLOBAL"] = new() { name = "GLOBAL", type = "Selector", now = "node-a", all = ["node-a", "node-b"] },
                ["node-a"] = new() { name = "node-a", type = "Shadowsocks" },
                ["node-b"] = new() { name = "node-b", type = "Shadowsocks" },
            },
        };
        typeof(ClashProxiesViewModel)
            .GetField("_clashItem", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, item);
        vm.SelectedGroup = new ClashProxyModel { Name = "GLOBAL", Type = "Selector" };
        vm.SelectedDetail = new ClashProxyModel { Name = "node-a", Type = "Shadowsocks" };
    }

    private static ConnectionItem SampleConnection(string id, string host) => new()
    {
        id = id,
        metadata = new MetadataItem
        {
            network = "tcp",
            type = "HTTP",
            host = host,
            sourceIP = "127.0.0.1",
            sourcePort = "50000",
            destinationIP = "203.0.113.10",
            destinationPort = "443",
        },
        start = DateTime.Now.AddSeconds(-10),
        chains = ["DIRECT"],
        rule = "DomainSuffix",
        rulePayload = "sample.test",
    };

    private static async Task InvokeAsync(object target, string method, params object?[] args)
    {
        var info = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)info.Invoke(target, args)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The expected condition was not reached in time.");
            }
            await Task.Delay(10);
        }
    }

    private sealed record CapturedRequest(string Method, string Path, string? Authorization, string Body);

    private sealed record ResponseSpec(int Status, string Body);

    /// <summary>Local Mihomo-controller stand-in that can answer several requests and be remapped between phases.</summary>
    private sealed class LocalController : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly ConcurrentDictionary<string, ResponseSpec> _routes = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<CapturedRequest> _requests = new();

        public string BaseUrl { get; }
        public int Port { get; }

        private LocalController(HttpListener listener, int port)
        {
            _listener = listener;
            Port = port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        public static LocalController Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return new LocalController(listener, port);
        }

        public LocalController Map(string method, string path, int status, string body = "")
        {
            _routes[$"{method.ToUpperInvariant()} {path}"] = new ResponseSpec(status, body);
            return this;
        }

        public IReadOnlyList<CapturedRequest> Requests => _requests.ToArray();

        public async Task<CapturedRequest> WaitForRequestAsync(int index, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < deadline)
            {
                var requests = Requests;
                if (requests.Count > index)
                {
                    return requests[index];
                }
                await Task.Delay(10);
            }
            throw new TimeoutException($"Request #{index} was not received.");
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (_cts.IsCancellationRequested || !_listener.IsListening)
                {
                    break;
                }
                catch
                {
                    continue;
                }
                _ = HandleAsync(context);
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var request = new CapturedRequest(
                    context.Request.HttpMethod,
                    context.Request.RawUrl ?? string.Empty,
                    context.Request.Headers["Authorization"],
                    body);
                _requests.Enqueue(request);
                var route = _routes.TryGetValue($"{request.Method} {request.Path}", out var spec)
                    ? spec
                    : new ResponseSpec(404, "{\"message\":\"unmapped test route\"}");
                context.Response.StatusCode = route.Status;
                var bytes = Encoding.UTF8.GetBytes(route.Body);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                if (bytes.Length > 0)
                {
                    await context.Response.OutputStream.WriteAsync(bytes);
                }
                context.Response.Close();
            }
            catch
            {
                try { context.Response.Abort(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            await Task.WhenAny(_loop, Task.Delay(1500));
            _cts.Dispose();
        }
    }

    /// <summary>Restores global config/host/secret state and collects snack notices for one VM test.</summary>
    private sealed class VmTestScope : IDisposable
    {
        private readonly IV2FluxHost _oldHost;
        private readonly Config _oldConfig;
        private readonly IDisposable _subscription;
        private readonly ConcurrentQueue<string> _notices = new();

        public IReadOnlyList<string> Notices => _notices.ToArray();

        private VmTestScope(IV2FluxHost oldHost, Config oldConfig)
        {
            _oldHost = oldHost;
            _oldConfig = oldConfig;
            _subscription = AppEvents.SendSnackMsgRequested.AsObservable().Subscribe(new NoticeObserver(_notices));
        }

        public static VmTestScope Create(LocalController controller)
        {
            var oldHost = V2FluxHost.Current;
            var oldConfig = ConfigState.Instance.Current;
            ClashApiManager.Instance.SetControllerSecret(null);
            V2FluxHost.Current = new ControllerHost { Port = controller.Port };
            ConfigState.Instance.SetCurrent(new Config
            {
                ClashUIItem = new ClashUIItem
                {
                    ConnectionsColumnItem = [],
                    ConnectionsAutoRefresh = false,
                    ProxiesAutoRefresh = false,
                },
            });
            return new VmTestScope(oldHost, oldConfig);
        }

        public void Dispose()
        {
            _subscription.Dispose();
            V2FluxHost.Current = _oldHost;
            ConfigState.Instance.SetCurrent(_oldConfig);
            ClashApiManager.Instance.SetControllerSecret(null);
        }
    }

    private sealed class NoticeObserver(ConcurrentQueue<string> notices) : IObserver<string>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(string value) => notices.Enqueue(value);
    }

    private sealed class ControllerHost : IV2FluxHost
    {
        public int? Port { get; init; }
        public bool IsEnabled => true;
        public bool KillSwitchEnabled => false;
        public string? ClashControllerSecret => null;
        public int? ClashControllerPort => Port;
        public int? RunningBridgePort => null;
        public int? RunningProtectPort => null;
        public bool IsTunOnlyMode => false;
        public bool CanStartTun => false;
        public bool IsHardKillSwitchArmed => false;
        public string? EgressGuardStatus => null;
        public string DisplayVersion => "test";
        public string UpdateVersion => "test";

        public Task OnCoreStartedAsync(CoreConfigContext? managedPreContext) => Task.CompletedTask;
        public Task OnCoreStoppedAsync() => Task.CompletedTask;
        public Task OnCoreFailedAsync(string reason) => Task.CompletedTask;
        public Task SetKillSwitchAsync(bool enabled) => Task.CompletedTask;
        public Task<RetResult> ExportDiagnosticLogAsync() => Task.FromResult(new RetResult(false, "test host", null));
        public bool IsV2Flux(ProfileItem node) => false;
        public Task<SubscriptionMode?> AskSubscriptionModeAsync(IReadOnlyList<string> urls) => Task.FromResult<SubscriptionMode?>(null);
        public ProfileItem? CreateTunPreCore(ProfileItem node, Config config) => null;
        public RetResult GenerateAdaptedXrayConfig(ProfileItem node, string fileName) => new(false, "test host", null);
        public RetResult GenerateMihomoConfig(CoreConfigContext preContext, string fileName) => new(false, "test host", null);
        public string? BuildPreviewMihomoConfig(string? userRulesText) => null;
        public string? BuildPreviewMihomoConfig(ProfileItem node, string? userRulesText = null, string? globalRulesText = null) => null;
        public LoadedCoreConfig? GetLoadedMihomoConfig() => null;
        public LoadedCoreConfig? GetLoadedXrayConfig() => null;
        public string? GetRunningMihomoYaml() => null;
        public void OnHotSwitchRolledBack() { }
        public bool IsCandidateRedundant(ProfileItem preNode) => false;
        public void DiscardCandidate(ProfileItem preNode) { }
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
        public Task<RetResult> TryHotReloadConfigAsync() => Task.FromResult(new RetResult(false, "test host", null));
        public Task<RetResult> DisarmHardKillSwitchAsync() => Task.FromResult(new RetResult(true, "test host", null));
        public Task<RetResult> ArmTransitionGuardAsync() => Task.FromResult(new RetResult(true, "test host", null));
        public Task RecoverEgressGuardAsync() => Task.CompletedTask;
        public Task OnAppClosingAsync() => Task.CompletedTask;
        public bool IsRunningTunCompatible(CoreConfigContext? preContext) => false;
    }
}
