using System.Text.Json.Nodes;
using V2FlashL.Core;

namespace V2FlashL.Tests;

public class OrdinaryXrayAdaptationTests
{
    [Test]
    public async Task OrdinaryFullConfigIsBridgedAndRoutingConverted()
    {
        const string json = """
        {"inbounds":[{"protocol":"tun","tag":"old"}],"outbounds":[
          {"protocol":"vless","tag":"remote","streamSettings":{"network":"tcp"}},
          {"protocol":"freedom","tag":"direct"},{"protocol":"blackhole","tag":"block"}],
         "routing":{"rules":[
          {"type":"field","ruleTag":"normal tag","domain":["domain:example.org"],"outboundTag":"direct"},
          {"type":"field","ip":["geoip:private"],"outboundTag":"block"}]}}
        """;
        var item = XrayPayloadParser.Parse(json)[0];
        var adapted = XrayConfigAdapter.Adapt(item.Source,
            new AdapterOptions(2080, "user", "pass", 2081, new byte[16], "hash"));
        var rules = XrayRuleConverter.Convert(item.Source["routing"]!["rules"]!.AsArray(), item.MainOutboundTag,
            MihomoConfigGenerator.ProxyName, adapted.OutboundProtocols);
        var inbound = adapted.Config["inbounds"]!.AsArray();
        await Assert.That(inbound.Count).IsEqualTo(1);
        await Assert.That(inbound[0]!["protocol"]!.GetValue<string>()).IsEqualTo("socks");
        await Assert.That(adapted.Config["outbounds"]![0]!["tag"]!.GetValue<string>()).IsEqualTo("remote");
        await Assert.That(adapted.Config["outbounds"]![0]!["streamSettings"]!["sockopt"]!["dialerProxy"]!.GetValue<string>()).IsEqualTo("v2fl-protect");
        await Assert.That(string.Join('\n', rules.Lines)).Contains("DOMAIN-SUFFIX,example.org,DIRECT");
        await Assert.That(string.Join('\n', rules.Lines)).Contains("GEOIP,private,REJECT,no-resolve");
        await Assert.That(rules.Report.Incomplete).IsFalse();
    }
}
