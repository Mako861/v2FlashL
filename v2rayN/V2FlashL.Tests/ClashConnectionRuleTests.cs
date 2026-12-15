using ServiceLib.Common;
using ServiceLib.Models.Dto;

namespace V2FlashL.Tests;

/// <summary>
/// The Mihomo panel must show the complete matched rule: `rule` is only the
/// normalised type and `rulePayload` holds the payload; logical rules already
/// carry their full expression in the payload.
/// </summary>
public class ClashConnectionRuleTests
{
    [Test]
    [Arguments("DomainSuffix", "suffix.test", "DomainSuffix(suffix.test)")]
    [Arguments("DomainRegex", @"(?-i)^regex-[0-9]{1,3}\.regex-long-domain-name\.test$", @"DomainRegex((?-i)^regex-[0-9]{1,3}\.regex-long-domain-name\.test$)")]
    [Arguments("AND", "((DomainSuffix,and.test) && (Network,tcp))", "AND((DomainSuffix,and.test) && (Network,tcp))")]
    [Arguments("OR", "((DomainSuffix,or-one.test) || (DomainSuffix,or-two.test))", "OR((DomainSuffix,or-one.test) || (DomainSuffix,or-two.test))")]
    [Arguments("AND", "((OR,((DomainSuffix,nested-a.test) || (DomainSuffix,nested-b.test))) && (DstPort,18095))", "AND((OR,((DomainSuffix,nested-a.test) || (DomainSuffix,nested-b.test))) && (DstPort,18095))")]
    [Arguments("NOT", "(!(DomainSuffix,not.test))", "NOT(!(DomainSuffix,not.test))")]
    [Arguments("SubRules", "(DOMAIN-SUFFIX,sub.test)", "SubRules(DOMAIN-SUFFIX,sub.test)")]
    [Arguments("ProcessNameRegex", "^curl$", "ProcessNameRegex(^curl$)")]
    [Arguments("IPCIDR", "203.0.113.0/24", "IPCIDR(203.0.113.0/24)")]
    [Arguments("GeoIP", "private", "GeoIP(private)")]
    [Arguments("RuleSet", "probe-set", "RuleSet(probe-set)")]
    [Arguments("Match", "", "Match")]
    [Arguments("DomainRegex", "(?:foo|bar)", "DomainRegex((?:foo|bar))")]
    public async Task FormatCombinesTypeAndPayloadWithoutRedundantParens(string rule, string payload, string expected)
    {
        await Assert.That(ClashRuleFormatter.Format(rule, payload)).IsEqualTo(expected);
    }

    [Test]
    public async Task FormatHandlesEmptyValuesAndNeverTruncatesLongPayload()
    {
        await Assert.That(ClashRuleFormatter.Format(null, null)).IsEqualTo("");
        await Assert.That(ClashRuleFormatter.Format("DomainSuffix", "   ")).IsEqualTo("DomainSuffix");
        await Assert.That(ClashRuleFormatter.Format("", "orphan-payload")).IsEqualTo("orphan-payload");

        var longRegex = "^" + string.Join("|", Enumerable.Range(0, 40).Select(i => $"very-long-domain-{i}\\.example\\.test")) + "$";
        var formatted = ClashRuleFormatter.Format("DomainRegex", longRegex);
        await Assert.That(formatted).IsEqualTo($"DomainRegex({longRegex})");
        await Assert.That(formatted.Length).IsGreaterThan(1000);
    }

    [Test]
    public async Task HintsExplainRulesWhoseInternalsMihomoDoesNotExpose()
    {
        await Assert.That(ClashRuleFormatter.Hint("Match")).Contains("MATCH");
        await Assert.That(ClashRuleFormatter.Hint("RuleSet")).Contains("rule-set");
        await Assert.That(ClashRuleFormatter.Hint("SubRules")).Contains("sub-rule");
        await Assert.That(ClashRuleFormatter.Hint("DomainSuffix")).IsNull();
    }

    [Test]
    public async Task ConnectionsJsonKeepsFullRulePayloadForEveryRuleKind()
    {
        const string json = """
        {
          "downloadTotal": 10,
          "uploadTotal": 5,
          "connections": [
            {"id":"1","rule":"DomainRegex","rulePayload":"(?-i)^regex-[0-9]{1,3}\\.regex-long-domain-name\\.test$","chains":["DIRECT"],"metadata":{"host":"regex-42.regex-long-domain-name.test","network":"tcp"}},
            {"id":"2","rule":"AND","rulePayload":"((OR,((DomainSuffix,nested-a.test) || (DomainSuffix,nested-b.test))) && (DstPort,18095))","chains":["DIRECT"],"metadata":{"host":"nested-b.test","network":"tcp"}},
            {"id":"3","rule":"RuleSet","rulePayload":"probe-set","chains":["DIRECT"],"metadata":{"host":"ruleset.test","network":"tcp"}},
            {"id":"4","rule":"Match","rulePayload":"","chains":["→ Xray"],"metadata":{"host":"other.test","network":"tcp"}},
            {"id":"5","rule":"NOT","rulePayload":"(!(DomainSuffix,not.test))","chains":["DIRECT"],"metadata":{"host":"not.test","network":"tcp"}},
            {"id":"6","rule":"GeoIP","rulePayload":"private","chains":["DIRECT"],"metadata":{"host":"","destinationIP":"192.168.1.10","network":"tcp"}}
          ]
        }
        """;

        var parsed = JsonUtils.Deserialize<ClashConnections>(json)!;
        await Assert.That(parsed.connections!).Count().IsEqualTo(6);
        await Assert.That(ClashRuleFormatter.Format(parsed.connections![0].rule, parsed.connections[0].rulePayload))
            .IsEqualTo(@"DomainRegex((?-i)^regex-[0-9]{1,3}\.regex-long-domain-name\.test$)");
        await Assert.That(ClashRuleFormatter.Format(parsed.connections[1].rule, parsed.connections[1].rulePayload))
            .IsEqualTo("AND((OR,((DomainSuffix,nested-a.test) || (DomainSuffix,nested-b.test))) && (DstPort,18095))");
        await Assert.That(ClashRuleFormatter.Format(parsed.connections[3].rule, parsed.connections[3].rulePayload))
            .IsEqualTo("Match");
    }
}
