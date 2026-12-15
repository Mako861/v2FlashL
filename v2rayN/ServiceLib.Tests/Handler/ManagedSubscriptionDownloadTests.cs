using ServiceLib.V2FlashL;

namespace ServiceLib.Tests.Handler;

public class ManagedSubscriptionDownloadTests
{
    private const string Ordinary = """{"inbounds":[{"protocol":"tun"}],"outbounds":[{"protocol":"vless","tag":"proxy"},{"protocol":"freedom","tag":"direct"}],"routing":{"rules":[{"type":"field","ruleTag":"ordinary tag","domain":["domain:example.org"],"outboundTag":"direct"}]}}""";
    private const string Marked = """{"outbounds":[{"protocol":"vless"}],"routing":{"rules":[{"ruleTag":"USER_CUSTOM_RULES"}]}}""";
    private const string Regex = """{"outbounds":[{"protocol":"vless"}],"routing":{"rules":[{"process":["path-regexp:(?i).*App"],"outboundTag":"proxy"}]}}""";

    [Test]
    public async Task ForkMarkersPreservePayloadAndUseOneRequest()
    {
        foreach (var payload in new[] { Marked, Regex })
        {
            var agents = new List<string>();
            var result = await ManagedSubscriptionDownload.Download("https://example.test/", true, "ignored", (url, agent) =>
            {
                agents.Add(agent);
                return Task.FromResult(payload);
            });
            await result.Content.Should().BeEqualTo(payload);
            await result.UsedFallback.Should().BeFalse();
            await agents.Count.Should().BeEqualTo(1);
            await agents[0].Should().BeEqualTo(V2FlashLConstants.UserAgentV2FlashL);
        }
    }

    [Test]
    public async Task OrdinaryConfigRetriesAndNotifiesOnceAfterImport()
    {
        var agents = new List<string>();
        var result = await ManagedSubscriptionDownload.Download("https://example.test/", true, "ignored", (url, agent) =>
        {
            agents.Add(agent);
            return Task.FromResult(Ordinary);
        });
        var messages = new List<string>();
        ManagedSubscriptionDownload.NotifyFallback(result.UsedFallback, true, messages.Add);
        await result.Content.Should().BeEqualTo(Ordinary);
        await result.UsedFallback.Should().BeTrue();
        await agents.Count.Should().BeEqualTo(2);
        await agents[0].Should().BeEqualTo(V2FlashLConstants.UserAgentV2FlashL);
        await agents[1].Should().BeEqualTo(V2FlashLConstants.UserAgentV2RayN);
        await messages.Count.Should().BeEqualTo(1);
        await messages[0].Should().Contain("v2RayN");
    }

    [Test]
    public async Task RepeatAndNetworkErrorsArePredictable()
    {
        var agents = new List<string>();
        Task<string> Download(string url, string agent) { agents.Add(agent); return Task.FromResult(Ordinary); }
        var one = await ManagedSubscriptionDownload.Download("https://example.test/", true, "unchanged", Download);
        var two = await ManagedSubscriptionDownload.Download("https://example.test/", true, "unchanged", Download);
        await one.UsedFallback.Should().BeTrue();
        await two.UsedFallback.Should().BeTrue();
        await agents.Count.Should().BeEqualTo(4);
        await agents[2].Should().BeEqualTo(V2FlashLConstants.UserAgentV2FlashL);
        var failed = await ManagedSubscriptionDownload.Download("https://example.test/", true, "unchanged", (url, agent) =>
            Task.FromResult(agent == V2FlashLConstants.UserAgentV2FlashL ? Ordinary : ""));
        var messages = new List<string>();
        ManagedSubscriptionDownload.NotifyFallback(failed.UsedFallback, false, messages.Add);
        await failed.Content.Should().BeEqualTo("");
        await messages.Count.Should().BeEqualTo(0);
        agents.Clear();
        var firstFailure = await ManagedSubscriptionDownload.Download("https://example.test/", true, "unchanged", (url, agent) =>
        {
            agents.Add(agent);
            return Task.FromResult("");
        });
        await firstFailure.Content.Should().BeEqualTo("");
        await agents.Count.Should().BeEqualTo(1);
    }

    [Test]
    public async Task NormalSubscriptionKeepsItsAgentAndNeverNegotiates()
    {
        var agents = new List<string>();
        var result = await ManagedSubscriptionDownload.Download("https://example.test/", false, "custom-agent", (url, agent) =>
        {
            agents.Add(agent);
            return Task.FromResult(Ordinary);
        });
        await result.Content.Should().BeEqualTo(Ordinary);
        await result.UsedFallback.Should().BeFalse();
        await agents.Count.Should().BeEqualTo(1);
        await agents[0].Should().BeEqualTo("custom-agent");
    }
}
