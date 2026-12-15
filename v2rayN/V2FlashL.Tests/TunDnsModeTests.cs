using System.Text.Json.Nodes;
using ServiceLib.Models.Configs;
using V2FlashL.Core;
using V2FlashL.Integration;

namespace V2FlashL.Tests;

public class TunDnsModeTests
{
    [Test]
    public async Task DefaultLeavesTunDnsModeUnsetAndKeepsFakeIp()
    {
        var yaml = Generate(new TunSettings());

        await Assert.That(yaml).DoesNotContain("dns-mode:");
        await Assert.That(yaml).Contains("enhanced-mode: fake-ip");
    }

    [Test]
    [Arguments("disabled")]
    [Arguments("native")]
    [Arguments("hijack")]
    public async Task UiDnsModesArePassedToTunDnsMode(string mode)
    {
        var yaml = Generate(new TunSettings(TunDnsMode: mode));

        await Assert.That(yaml).Contains($"  dns-mode: '{mode}'");
        await Assert.That(yaml).Contains("enhanced-mode: fake-ip");
    }

    [Test]
    public async Task LegacyRedirHostControlsEnhancedModeNotTunDnsMode()
    {
        var yaml = Generate(new TunSettings(DnsMode: "redir-host"));

        await Assert.That(yaml).Contains("enhanced-mode: redir-host");
        await Assert.That(yaml).DoesNotContain("dns-mode:");
    }

    [Test]
    public async Task InvalidTunDnsModeIsRejected()
    {
        await Assert.That(() => Generate(new TunSettings(TunDnsMode: "bogus"))).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(null)]
    [Arguments("Default")]
    [Arguments("disabled")]
    [Arguments("native")]
    [Arguments("hijack")]
    [Arguments("redir-host")]
    public async Task BuildTunSettingsForcesDnsLeakSafeEnvelope(string? uiMode)
    {
        // Legacy values must not reopen a leak path: auto-route + strict-route
        // + dns-mode hijack are mandatory, route exclusions are ignored.
        var tun = V2FlashLHostImpl.BuildTunSettings(new TunModeItem
        {
            DnsMode = uiMode,
            AutoRoute = false,
            StrictRoute = false,
            RouteExcludeAddress = ["192.168.0.0/16", "10.0.0.0/8"],
        });

        await Assert.That(tun.TunDnsMode).IsEqualTo("hijack");
        await Assert.That(tun.AutoRoute).IsTrue();
        await Assert.That(tun.StrictRoute).IsTrue();
        await Assert.That(tun.RouteExcludeAddress).IsNull();
        await Assert.That(tun.DnsMode).IsEqualTo(uiMode == "redir-host" ? "redir-host" : "fake-ip");
    }

    [Test]
    public async Task GeneratedManagedConfigHasNoDnsDirectBypass()
    {
        var tun = V2FlashLHostImpl.BuildTunSettings(new TunModeItem
        {
            DnsMode = "disabled",
            AutoRoute = false,
            StrictRoute = false,
            RouteExcludeAddress = ["192.168.0.0/16"],
        });
        var yaml = Generate(tun);

        await Assert.That(yaml).Contains("  dns-mode: 'hijack'");
        await Assert.That(yaml).Contains("  auto-route: true");
        await Assert.That(yaml).Contains("  strict-route: true");
        await Assert.That(yaml).Contains("  dns-hijack:");
        await Assert.That(yaml).Contains("    - 'any:53'");
        await Assert.That(yaml).Contains("    - 'tcp://any:53'");
        await Assert.That(yaml).Contains("enhanced-mode: fake-ip");
        await Assert.That(yaml).DoesNotContain("route-exclude-address");
        // No unconditional DIRECT rules for DNS resolvers or DoT (port 853).
        await Assert.That(yaml).DoesNotContain("(DST-PORT,53)),DIRECT");
        await Assert.That(yaml).DoesNotContain("(DST-PORT,853)),DIRECT");
        await Assert.That(yaml).DoesNotContain("1.1.1.1/32,no-resolve");
    }

    private static string Generate(TunSettings tun)
        => MihomoConfigGenerator.Generate(new(Plan(), ConvertRules("[]"), Tun: tun));

    private static BridgePlan Plan()
        => XrayConfigAdapter.Adapt(JsonNode.Parse("""{"outbounds":[{"protocol":"vless","tag":"remote"}]}""")!.AsObject(),
            new AdapterOptions(2080, "bridge-user", "bridge-pass", 2081, Enumerable.Range(1, 16).Select(x => (byte)x).ToArray(), "hash")).Plan;

    private static ConvertedRules ConvertRules(string json)
        => XrayRuleConverter.Convert(JsonNode.Parse(json)!.AsArray(), "remote", MihomoConfigGenerator.ProxyName);
}
