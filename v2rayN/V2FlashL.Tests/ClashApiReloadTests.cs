using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ServiceLib.Manager;

namespace V2FlashL.Tests;

public class ClashApiReloadTests
{
    [Test]
    public async Task ReloadSendsPayloadWithBearerSecretAndAccepts204()
    {
        await using var listener = await OneShotListener.StartAsync(204, string.Empty);
        var reload = ClashApiManager.ReloadConfigAtAsync(listener.BaseUrl, "s3cret", "mode: global\nrules: []\n");
        var request = await listener.Request.WaitAsync(TimeSpan.FromSeconds(10));
        var result = await reload.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(result.Success).IsTrue();
        await Assert.That(request.Method).IsEqualTo("PUT");
        await Assert.That(request.Path).IsEqualTo("/configs?force=true");
        await Assert.That(request.Authorization).IsEqualTo("Bearer s3cret");
        var body = JsonNode.Parse(request.Body)!.AsObject();
        await Assert.That(body["payload"]!.GetValue<string>()).IsEqualTo("mode: global\nrules: []\n");
    }

    [Test]
    public async Task ReloadReportsRejectedConfigurationAndKeepsErrorText()
    {
        await using var listener = await OneShotListener.StartAsync(400, "{\"message\":\"proxy not found\"}");
        var reload = ClashApiManager.ReloadConfigAtAsync(listener.BaseUrl, null, "rules: []\n");
        var request = await listener.Request.WaitAsync(TimeSpan.FromSeconds(10));
        var result = await reload.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Msg!).Contains("400").And.Contains("proxy not found");
        await Assert.That(request.Authorization).IsNull();
    }

    private sealed record CapturedRequest(string Method, string Path, string? Authorization, string Body);

    private sealed class OneShotListener : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task<CapturedRequest> _requestTask;
        private readonly Task _responseTask;

        public string BaseUrl { get; }
        public Task<CapturedRequest> Request => _requestTask;

        private OneShotListener(HttpListener listener, int port, int status, string responseBody)
        {
            _listener = listener;
            BaseUrl = $"http://127.0.0.1:{port}";
            _responseTask = Task.Run(async () =>
            {
                var context = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var captured = new CapturedRequest(
                    context.Request.HttpMethod,
                    context.Request.RawUrl ?? string.Empty,
                    context.Request.Headers["Authorization"],
                    body);
                context.Response.StatusCode = status;
                var bytes = Encoding.UTF8.GetBytes(responseBody);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
                Captured = captured;
            });
            _requestTask = Task.Run(async () =>
            {
                while (Captured is null) await Task.Delay(5);
                return Captured!;
            });
        }

        private CapturedRequest? Captured { get; set; }

        public static Task<OneShotListener> StartAsync(int status, string responseBody)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            return Task.FromResult(new OneShotListener(listener, port, status, responseBody));
        }

        public async ValueTask DisposeAsync()
        {
            try { await Task.WhenAny(_responseTask, Task.Delay(1500)); } catch { }
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }
}
