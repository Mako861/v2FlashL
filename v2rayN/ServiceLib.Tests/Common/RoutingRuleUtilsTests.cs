namespace ServiceLib.Tests.Common;

public class RoutingRuleUtilsTests
{
    private static RulesItem RoutingRule() => new()
    {
        Enabled = true,
        RuleType = ERuleType.Routing,
        OutboundTag = Global.ProxyTag,
    };

    [Test]
    public async Task IsCatchAllRule_EmptyRule_IsCatchAll()
    {
        await RoutingRuleUtils.IsCatchAllRule(RoutingRule()).Should().BeTrue();
    }

    [Test]
    public async Task IsCatchAllRule_WildcardValues_AreCatchAll()
    {
        var rule = RoutingRule();
        rule.Port = "0-65535";
        rule.Ip = [" 0.0.0.0/0 ", " ::/0 "];
        rule.Network = "tcp,udp";

        await RoutingRuleUtils.IsCatchAllRule(rule).Should().BeTrue();
    }

    [Test]
    [Arguments("0.0.0.0/0")]
    [Arguments("::/0")]
    public async Task IsCatchAllRule_SingleFamilyWildcard_IsNotCatchAll(string wildcard)
    {
        var rule = RoutingRule();
        rule.Ip = [wildcard];

        await RoutingRuleUtils.IsCatchAllRule(rule).Should().BeFalse();
    }

    [Test]
    public async Task IsCatchAllRule_SingleCondition_IsNotCatchAll()
    {
        var inbound = RoutingRule();
        inbound.InboundTag = ["socks"];
        await RoutingRuleUtils.IsCatchAllRule(inbound).Should().BeFalse();

        var port = RoutingRule();
        port.Port = "443";
        await RoutingRuleUtils.IsCatchAllRule(port).Should().BeFalse();

        var ip = RoutingRule();
        ip.Ip = ["geoip:cn"];
        await RoutingRuleUtils.IsCatchAllRule(ip).Should().BeFalse();
    }

    [Test]
    public async Task IsCatchAllRule_AllowingRegularExpression_IsNotCatchAll()
    {
        var rule = RoutingRule();
        rule.Domain = ["regexp:.*"];

        await RoutingRuleUtils.IsCatchAllRule(rule).Should().BeFalse();
    }

    [Test]
    public async Task IsCatchAllRule_DnsOrDisabledRule_IsNotCatchAllUnlessForced()
    {
        var dns = RoutingRule();
        dns.RuleType = ERuleType.DNS;
        await RoutingRuleUtils.IsCatchAllRule(dns).Should().BeFalse();

        var disabled = RoutingRule();
        disabled.Enabled = false;
        await RoutingRuleUtils.IsCatchAllRule(disabled).Should().BeFalse();
        await RoutingRuleUtils.IsCatchAllRule(disabled, true).Should().BeTrue();
    }

    [Test]
    public async Task Normalize_TrailingCatchAll_BecomesFinalOutbound()
    {
        var catchAll = RoutingRule();
        catchAll.OutboundTag = Global.DirectTag;
        catchAll.Port = "0-65535";
        catchAll.Network = "tcp,udp";
        var rules = new List<RulesItem>
        {
            new()
            {
                Enabled = true,
                RuleType = ERuleType.Routing,
                OutboundTag = Global.ProxyTag,
                Domain = ["full:example.com"],
            },
            catchAll,
        };

        var result = RoutingRuleUtils.Normalize(rules, null);

        await result.Changed.Should().BeTrue();
        await result.Rules.Count.Should().BeEqualTo(1);
        await result.RemovedCount.Should().BeEqualTo(1);
        await result.FinalOutboundTag.Should().BeEqualTo(Global.DirectTag);
    }

    [Test]
    public async Task Normalize_DualStackCatchAll_DropsLaterRoutingRulesAndKeepsDnsRules()
    {
        var catchAll = RoutingRule();
        catchAll.OutboundTag = Global.DirectTag;
        catchAll.Ip = [" 0.0.0.0/0 ", "::/0"];
        var rules = new List<RulesItem>
        {
            new()
            {
                Enabled = true,
                RuleType = ERuleType.Routing,
                OutboundTag = Global.ProxyTag,
                Domain = ["full:before.example.com"],
            },
            catchAll,
            new()
            {
                Enabled = true,
                RuleType = ERuleType.Routing,
                OutboundTag = Global.ProxyTag,
                Domain = ["full:unreachable.example.com"],
            },
            new()
            {
                Enabled = true,
                RuleType = ERuleType.DNS,
                OutboundTag = "cloudflare",
                Domain = ["full:dns.example.com"],
            },
        };

        var result = RoutingRuleUtils.Normalize(rules, null);

        await result.Changed.Should().BeTrue();
        await result.FinalOutboundTag.Should().BeEqualTo(Global.DirectTag);
        await result.Rules.Count.Should().BeEqualTo(2);
        await result.Rules.Any(it => it.RuleType == ERuleType.DNS).Should().BeTrue();
        await result.Rules.Any(it => it.Domain?.Contains("full:unreachable.example.com") == true).Should().BeFalse();
        await result.Rules.Any(it => it.Domain?.Contains("full:before.example.com") == true).Should().BeTrue();

        var repeated = RoutingRuleUtils.Normalize(result.Rules, result.FinalOutboundTag);

        await repeated.Changed.Should().BeFalse();
        await repeated.RemovedCount.Should().BeEqualTo(0);
        await repeated.FinalOutboundTag.Should().BeEqualTo(result.FinalOutboundTag);
        await repeated.Rules.SequenceEqual(result.Rules).Should().BeTrue();
    }

    [Test]
    [Arguments("::/0", Global.BlockTag)]
    [Arguments("2001:db8::/32", Global.DirectTag)]
    public async Task Normalize_Ipv4WildcardBeforeIpv6Rule_KeepsBothRules(string ipv6Cidr, string ipv6Outbound)
    {
        var ipv4Rule = RoutingRule();
        ipv4Rule.Ip = ["0.0.0.0/0"];
        var ipv6Rule = RoutingRule();
        ipv6Rule.Ip = [ipv6Cidr];
        ipv6Rule.OutboundTag = ipv6Outbound;
        List<RulesItem> rules = [ipv4Rule, ipv6Rule];

        var result = RoutingRuleUtils.Normalize(rules, Global.DirectTag);

        await result.Changed.Should().BeFalse();
        await result.RemovedCount.Should().BeEqualTo(0);
        await result.FinalOutboundTag.Should().BeEqualTo(Global.DirectTag);
        await result.Rules.SequenceEqual([ipv4Rule, ipv6Rule]).Should().BeTrue();
    }

    [Test]
    public async Task Normalize_TrailingIpv6Wildcard_DoesNotSetFinalOutbound()
    {
        var rule = RoutingRule();
        rule.Ip = ["::/0"];

        var result = RoutingRuleUtils.Normalize([rule]);

        await result.Changed.Should().BeFalse();
        await result.RemovedCount.Should().BeEqualTo(0);
        await (result.FinalOutboundTag is null).Should().BeTrue();
        await result.Rules.SequenceEqual([rule]).Should().BeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Normalize_EmptyOrDnsOnly_KeepsRulesAndExistingFinal(bool hasDns)
    {
        var dns = RoutingRule();
        dns.RuleType = ERuleType.DNS;
        List<RulesItem> rules = hasDns ? [dns] : [];

        var result = RoutingRuleUtils.Normalize(rules, Global.DirectTag);

        await result.Changed.Should().BeFalse();
        await result.RemovedCount.Should().BeEqualTo(0);
        await result.FinalOutboundTag.Should().BeEqualTo(Global.DirectTag);
        await result.Rules.SequenceEqual(rules).Should().BeTrue();
    }

    [Test]
    public async Task Normalize_NoCatchAll_KeepsRulesAndExistingFinal()
    {
        var rules = new List<RulesItem>
        {
            new()
            {
                Enabled = true,
                RuleType = ERuleType.Routing,
                OutboundTag = Global.ProxyTag,
                Domain = ["full:example.com"],
            },
        };

        var result = RoutingRuleUtils.Normalize(rules, Global.DirectTag);

        await result.Changed.Should().BeFalse();
        await result.Rules.Count.Should().BeEqualTo(1);
        await result.FinalOutboundTag.Should().BeEqualTo(Global.DirectTag);
    }

    [Test]
    public async Task Normalize_CatchAllWithoutOutbound_FallsBackToProxy()
    {
        var result = RoutingRuleUtils.Normalize([RoutingRule()], null);

        await result.Changed.Should().BeTrue();
        await result.Rules.Count.Should().BeEqualTo(0);
        await result.FinalOutboundTag.Should().BeEqualTo(Global.ProxyTag);
    }

    [Test]
    public async Task GetFinalOutboundTag_UsesStoredValueOrProxy()
    {
        await RoutingRuleUtils.GetFinalOutboundTag(null).Should().BeEqualTo(Global.ProxyTag);
        await RoutingRuleUtils.GetFinalOutboundTag(new RoutingItem()).Should().BeEqualTo(Global.ProxyTag);
        await RoutingRuleUtils.GetFinalOutboundTag(new RoutingItem { FinalOutboundTag = Global.DirectTag })
            .Should().BeEqualTo(Global.DirectTag);
    }
}
