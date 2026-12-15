using System.Diagnostics;
using System.Text.Json.Nodes;
using V2FlashL.Core;

namespace V2FlashL.Tests;

/// <summary>
/// Regression coverage for routing conversion into Mihomo. In particular,
/// subscription configs commonly start with an inbound-specific DNS rule
/// (inboundTag = dnsapp); migration to the single v2fl-bridge inbound must not
/// drop every later rule such as torrent DIRECT rules.
/// </summary>
public class XrayRuleConversionTests
{
    private const string Remote = "proxy";
    private const string Bridge = "v2fl-bridge";

    [Test]
    public async Task RemovedInboundRuleIsInformationalAndTorrentDirectRulesSurvive()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","ruleTag":"DNS-DOH","inboundTag":["dnsapp"],"outboundTag":"proxy"},
          {"type":"field","ruleTag":"local","ip":["geoip:private"],"outboundTag":"direct"},
          {"type":"field","ruleTag":"torrent-port","port":"6881-6999","outboundTag":"direct"},
          {"type":"field","ruleTag":"torrent-process","process":["regexp:(?i)^qbittorrent(?:\\.exe)?$","regexp:(?i)^transmission(?:-qt)?(?:\\.exe)?$"],"outboundTag":"direct"},
          {"type":"field","ruleTag":"final","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            new Dictionary<string, string> { [Remote] = "vless", ["direct"] = "freedom" },
            sourceInboundTags: ["tun", "socks", "http"]);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(1);
        await Assert.That(converted.Report.Skipped[0]).Contains("inboundTag [dnsapp]");
        await Assert.That(converted.Report.Skipped[0]).Contains("informational skip only");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
        await Assert.That(converted.Lines).Contains("GEOIP,private,DIRECT,no-resolve");
        await Assert.That(converted.Lines).Contains("DST-PORT,6881-6999,DIRECT");
        await Assert.That(converted.Lines.Any(line => line.StartsWith("PROCESS-NAME-REGEX,(?-i)(?i)^qbittorrent", StringComparison.Ordinal) && line.EndsWith(",DIRECT", StringComparison.Ordinal))).IsTrue();

        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        await Assert.That(yaml).Contains("DST-PORT,6881-6999,DIRECT");
        await Assert.That(yaml).Contains("torrent-process");
        await Assert.That(yaml).Contains("incomplete=false");
        await Assert.That(yaml).DoesNotContain("fail-safe fallback");
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
        await Assert.That(yaml).DoesNotContain($"'MATCH,{MihomoConfigGenerator.ProxyName}'");
    }

    [Test]
    public async Task BridgeInboundTagRuleKeepsOtherMatchersAndCanBeCatchAll()
    {
        var rules = JsonNode.Parse($$"""
        [
          {"type":"field","ruleTag":"bridge-domain","inboundTag":["{{Bridge}}"],"domain":["full:bridge.test"],"outboundTag":"direct"},
          {"type":"field","ruleTag":"bridge-final","inboundTag":"{{Bridge}}","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped).IsEmpty();
        await Assert.That(converted.Lines).Contains("DOMAIN,bridge.test,DIRECT");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");

        var nonFinal = XrayRuleConverter.Convert(JsonNode.Parse($$"""
        [
          {"type":"field","inboundTag":["{{Bridge}}"],"outboundTag":"direct"},
          {"type":"field","domain":["full:later.test"],"outboundTag":"proxy"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray(), Remote, MihomoConfigGenerator.ProxyName);
        await Assert.That(nonFinal.Report.Incomplete).IsTrue();
        await Assert.That(nonFinal.CatchAllPolicy).IsNull();
        await Assert.That(nonFinal.Lines).DoesNotContain("DOMAIN,later.test,→ Xray");
    }

    [Test]
    public async Task ExtendedInboundDeadRuleDoesNotHideUnsupportedOtherMatchers()
    {
        // inboundTag is ANDed with every other condition. When the inbound tag
        // itself refers to a removed inbound, the whole rule is dead even if it
        // also carries a matcher we cannot translate (e.g. protocol).
        var rules = JsonNode.Parse("""
        [
          {"type":"field","inboundTag":["dnsapp"],"protocol":"bittorrent","outboundTag":"direct"},
          {"type":"field","domain":["full:after.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            sourceInboundTags: ["tun", "socks", "http"]);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(1);
        await Assert.That(converted.Lines).Contains("DOMAIN,after.test,DIRECT");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
    }

    [Test]
    [Arguments("""[]""")]
    [Arguments("""42""")]
    [Arguments("""[""]""")]
    [Arguments("""["dnsapp",""]""")]
    [Arguments("""["bad\ntag"]""")]
    public async Task InvalidInboundTagStillFailsClosed(string inboundTag)
    {
        var rules = JsonNode.Parse($$"""
        [
          {"type":"field","inboundTag":{{inboundTag}},"outboundTag":"proxy"},
          {"type":"field","domain":["full:later.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.Report.Skipped.Single()).Contains("invalid or empty inboundTag");
        await Assert.That(converted.CatchAllPolicy).IsNull();
        await Assert.That(converted.Lines).IsEmpty();
    }

    [Test]
    public async Task DeadInboundAndBridgeInboundAreCommutativeWithOtherUnsupportedFields()
    {
        var rules = JsonNode.Parse($$"""
        [
          {"type":"field","inboundTag":["{{Bridge}}"],"protocol":"bittorrent","outboundTag":"direct"},
          {"type":"field","domain":["full:later.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        // The bridge tag matches adapted traffic, so the untranslatable protocol
        // matcher remains decision-affecting and later DIRECT rules are dropped.
        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.Report.Skipped.Single()).Contains("unsupported rule field");
        await Assert.That(converted.CatchAllPolicy).IsNull();
        await Assert.That(converted.Lines).IsEmpty();
    }

    [Test]
    public async Task OriginalInboundRuleStaysFailSafeWhenItsTrafficMayEnterTheBridge()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","inboundTag":["tun"],"outboundTag":"block"},
          {"type":"field","domain":["full:after.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            sourceInboundTags: ["tun", "socks", "http"]);

        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.Report.Skipped.Single()).Contains("original inbound");
        await Assert.That(converted.Lines).IsEmpty();
        await Assert.That(converted.CatchAllPolicy).IsNull();
        await Assert.That(MihomoConfigGenerator.Generate(new(Plan(), converted)).TrimEnd().EndsWith("'MATCH,→ Xray'")).IsTrue();

        // Without source-inbound knowledge the safe default is fail-safe as well.
        var unknownSource = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);
        await Assert.That(unknownSource.Report.Incomplete).IsTrue();

        // A tag that exists in neither the source inbounds nor the bridge is dead
        // and must not block later rules.
        var dead = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            sourceInboundTags: ["socks", "http"]);
        await Assert.That(dead.Report.Incomplete).IsFalse();
        await Assert.That(dead.Lines).Contains("DOMAIN,after.test,DIRECT");
        await Assert.That(dead.CatchAllPolicy).IsEqualTo("DIRECT");
    }

    [Test]
    public async Task ScalarDeadInboundTagIsInformationalAndDoesNotThrow()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","ruleTag":"DNS-DOH","inboundTag":"dnsapp","outboundTag":"proxy"},
          {"type":"field","domain":["full:after.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            sourceInboundTags: ["tun", "socks", "http"]);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped.Single()).Contains("matches no source inbound");
        await Assert.That(converted.Lines).Contains("DOMAIN,after.test,DIRECT");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
    }

    [Test]
    public async Task LegacyMarkerRangeIsPlannedReplacementNotIncompleteConversion()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","domain":["full:before.test"],"outboundTag":"direct"},
          {"type":"field","ruleTag":"USER_CUSTOM_RULES_START"},
          {"type":"field","domain":["full:placeholder.test"],"outboundTag":"proxy"},
          {"type":"field","ruleTag":"USER_CUSTOM_RULES_END"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped.Single()).Contains("legacy user rules range");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
        await Assert.That(yaml).DoesNotContain("fail-safe fallback");
    }

    [Test]
    public async Task RegexEndingWithNoResolveLiteralIsNotMistakenForFlag()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","domain":["regexp:^foo,no-resolve"],"outboundTag":"direct"},
          {"type":"field","process":["regexp:^bar,no-resolve"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Lines).Contains("DOMAIN-REGEX,(?-i)^foo,no-resolve,DIRECT");
        await Assert.That(converted.Lines).Contains("PROCESS-NAME-REGEX,(?-i)^bar,no-resolve,DIRECT");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");

        // Whitespace around a comma would be trimmed by Mihomo and change the
        // regex; such a rule is skipped fail-safe instead of silently altered.
        var spaced = XrayRuleConverter.Convert(JsonNode.Parse("""
        [{"type":"field","domain":["regexp:^a, b$"],"outboundTag":"direct"}]
        """)!.AsArray(), Remote, MihomoConfigGenerator.ProxyName);
        await Assert.That(spaced.Lines).IsEmpty();
        await Assert.That(spaced.Report.Incomplete).IsTrue();
    }

    [Test]
    public async Task RoutingScriptForcesFailSafeInsteadOfTrustingConvertedRules()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","domain":["full:scripted.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName,
            routingScriptPresent: true);

        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.Report.Skipped.Single()).Contains("routing.script");
        await Assert.That(converted.Lines).IsEmpty();
        await Assert.That(converted.CatchAllPolicy).IsNull();
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,→ Xray'")).IsTrue();
        await Assert.That(yaml).DoesNotContain("DOMAIN,scripted.test");
    }

    [Test]
    public async Task UnsupportedFieldReasonNamesTheOffendingMatcher()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","protocol":["bittorrent"],"outboundTag":"direct"},
          {"type":"field","domain":["full:after.test"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.Report.Skipped.Single()).Contains("unsupported rule field [protocol]");
        await Assert.That(converted.CatchAllPolicy).IsNull();
    }

    [Test]
    public async Task IpRulesFollowXrayDomainStrategy()
    {
        // Explicit catch-all matches in pass 1, so Xray's IPIfNonMatch never runs
        // pass 2 for domain targets: IP rules keep no-resolve in that case.
        var withCatchAll = JsonNode.Parse("""
        [
          {"type":"field","ip":["203.0.113.0/24","geoip:private"],"outboundTag":"direct"},
          {"type":"field","domain":["full:mixed.test"],"ip":["203.0.113.1"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();
        var catchAll = XrayRuleConverter.Convert(withCatchAll, Remote, MihomoConfigGenerator.ProxyName,
            domainStrategy: "IPIfNonMatch");
        await Assert.That(catchAll.Report.Incomplete).IsFalse();
        await Assert.That(catchAll.CatchAllPolicy).IsEqualTo("DIRECT");
        await Assert.That(catchAll.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve");
        await Assert.That(catchAll.Lines).Contains("GEOIP,private,DIRECT,no-resolve");
        await Assert.That(catchAll.Lines).Contains("AND,((DOMAIN,mixed.test),(IP-CIDR,203.0.113.1/32,no-resolve)),DIRECT");
        await Assert.That(catchAll.Lines.Count(line => line.Contains("IP-CIDR,203.0.113.0/24", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(catchAll.Report.Warnings.Any(warning => warning.Contains("explicit catch-all", StringComparison.Ordinal))).IsTrue();

        // Without a catch-all, pass 2 is reachable: resolving copies of all
        // IP-containing rules are appended after pass 1, in source order, before
        // the generated final MATCH (which falls back to Xray).
        var withoutCatchAll = JsonNode.Parse("""
        [
          {"type":"field","ip":["203.0.113.0/24","geoip:private"],"outboundTag":"direct"},
          {"type":"field","domain":["full:mixed.test"],"ip":["203.0.113.1"],"outboundTag":"direct"},
          {"type":"field","domain":["full:must-proxy.test"],"outboundTag":"proxy"}
        ]
        """)!.AsArray();
        var pass2 = XrayRuleConverter.Convert(withoutCatchAll, Remote, MihomoConfigGenerator.ProxyName,
            domainStrategy: "IPIfNonMatch");
        await Assert.That(pass2.Report.Incomplete).IsFalse();
        await Assert.That(pass2.CatchAllPolicy).IsNull();
        await Assert.That(pass2.Lines.SequenceEqual(new[]
        {
            "IP-CIDR,203.0.113.0/24,DIRECT,no-resolve",
            "GEOIP,private,DIRECT,no-resolve",
            "AND,((DOMAIN,mixed.test),(IP-CIDR,203.0.113.1/32,no-resolve)),DIRECT",
            "DOMAIN,must-proxy.test,→ Xray",
            "IP-CIDR,203.0.113.0/24,DIRECT",
            "GEOIP,private,DIRECT",
            "AND,((DOMAIN,mixed.test),(IP-CIDR,203.0.113.1/32)),DIRECT"
        })).IsTrue();
        await Assert.That(pass2.Report.Warnings.Any(warning => warning.Contains("second pass", StringComparison.Ordinal))).IsTrue();
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), pass2));
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,→ Xray'")).IsTrue();
        await Assert.That(yaml.IndexOf("DOMAIN,must-proxy.test", StringComparison.Ordinal))
            .IsLessThan(yaml.IndexOf("IP-CIDR,203.0.113.0/24,DIRECT'", StringComparison.Ordinal));

        // IPOnDemand resolves immediately at the IP condition; no duplicates.
        var onDemand = XrayRuleConverter.Convert(withoutCatchAll, Remote, MihomoConfigGenerator.ProxyName,
            domainStrategy: "IPOnDemand");
        await Assert.That(onDemand.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT");
        await Assert.That(onDemand.Lines).Contains("GEOIP,private,DIRECT");
        await Assert.That(onDemand.Lines).Contains("AND,((DOMAIN,mixed.test),(IP-CIDR,203.0.113.1/32)),DIRECT");
        await Assert.That(onDemand.Lines.Any(line => line.Contains("no-resolve", StringComparison.Ordinal))).IsFalse();
        await Assert.That(onDemand.Lines.Count(line => line.Contains("IP-CIDR,203.0.113.0/24", StringComparison.Ordinal))).IsEqualTo(1);

        // AsIs / unspecified: no-resolve, no duplicates.
        foreach (var strategy in new[] { null, "", "AsIs" })
        {
            var noResolve = XrayRuleConverter.Convert(withoutCatchAll, Remote, MihomoConfigGenerator.ProxyName,
                domainStrategy: strategy);
            await Assert.That(noResolve.Lines).Contains("IP-CIDR,203.0.113.0/24,DIRECT,no-resolve");
            await Assert.That(noResolve.Lines).Contains("GEOIP,private,DIRECT,no-resolve");
            await Assert.That(noResolve.Lines).Contains("AND,((DOMAIN,mixed.test),(IP-CIDR,203.0.113.1/32,no-resolve)),DIRECT");
            await Assert.That(noResolve.Lines.Count(line => line.Contains("IP-CIDR,203.0.113.0/24", StringComparison.Ordinal))).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ProcessRegexKeepsCaseSensitivityUnlessExpressionEnablesIgnoreCase()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","process":["regexp:^CURL$","regexp:(?i)^curl$","path-regexp:^/usr/bin/CURL$"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Lines).Contains("PROCESS-NAME-REGEX,(?-i)^CURL$,DIRECT");
        await Assert.That(converted.Lines).Contains("PROCESS-NAME-REGEX,(?-i)(?i)^curl$,DIRECT");
        await Assert.That(converted.Lines).Contains("PROCESS-PATH-REGEX,(?-i)^/usr/bin/CURL$,DIRECT");
    }

    [Test]
    public async Task RegexMatchersMayContainCommas()
    {
        var rules = JsonNode.Parse("""
        [
          {"type":"field","domain":["regexp:^a{1,2}$"],"outboundTag":"direct"},
          {"type":"field","process":["regexp:^b{1,2}$","path-regexp:^/x/[0-9]{1,2}$"],"outboundTag":"direct"},
          {"type":"field","network":"tcp,udp","outboundTag":"direct"}
        ]
        """)!.AsArray();

        var converted = XrayRuleConverter.Convert(rules, Remote, MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Lines).Contains("DOMAIN-REGEX,(?-i)^a{1,2}$,DIRECT");
        await Assert.That(converted.Lines).Contains("PROCESS-NAME-REGEX,(?-i)^b{1,2}$,DIRECT");
        await Assert.That(converted.Lines).Contains("PROCESS-PATH-REGEX,(?-i)^/x/[0-9]{1,2}$,DIRECT");
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");

        // Non-regex values with commas remain ambiguous and must not be guessed.
        var ambiguous = XrayRuleConverter.Convert(JsonNode.Parse("""
        [{"type":"field","domain":["keyword:a,b"],"outboundTag":"proxy"}]
        """)!.AsArray(), Remote, MihomoConfigGenerator.ProxyName);
        await Assert.That(ambiguous.Lines).IsEmpty();
        await Assert.That(ambiguous.Report.Incomplete).IsTrue();
        await Assert.That(ambiguous.Report.Skipped.Single()).Contains("ambiguous domain matcher");
    }

    [Test]
    public async Task RealFixtureConvertsTorrentRulesAndPassesMihomoValidationWhenAvailable()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../"));
        var fixture = Path.Combine(root, "artifacts", "configs", "Test_12.12.2026_15.33.02.json");
        var mihomo = Path.Combine(root, "_ai_tmp", "bin", "mihomo");
        Skip.When(!File.Exists(fixture), "Real subscription fixture is not present in this workspace.");

        var items = XrayPayloadParser.Parse(File.ReadAllText(fixture));
        await Assert.That(items).Count().IsEqualTo(29);
        // Every profile carries its own routing array; verify conversion for all
        // of them, then validate the generated Mihomo YAML for the first profile.
        foreach (var candidate in items)
        {
            var candidateAdapted = XrayConfigAdapter.Adapt(candidate.Source,
                new AdapterOptions(2080, "u", "p", 2081, new byte[16], "hash"));
            var candidateRouting = candidate.Source["routing"] as JsonObject;
            var candidateTags = ((candidate.Source["inbounds"] as JsonArray) ?? [])
                .OfType<JsonObject>()
                .Select(inbound => inbound["tag"]?.GetValue<string>())
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag!)
                .ToList();
            var candidateConverted = XrayRuleConverter.Convert(
                candidateRouting!["rules"]!.AsArray(), candidateAdapted.Plan.MainTag,
                MihomoConfigGenerator.ProxyName, candidateAdapted.OutboundProtocols,
                candidate.UserRulesMarker,
                sourceInboundTags: candidateTags,
                domainStrategy: candidateRouting["domainStrategy"]?.GetValue<string>());
            await Assert.That(candidateConverted.Report.Incomplete).IsFalse();
            await Assert.That(candidateConverted.Report.Skipped).Count().IsEqualTo(1);
            await Assert.That(candidateConverted.Lines.Count).IsGreaterThan(200);
            await Assert.That(candidateConverted.CatchAllPolicy).IsEqualTo("DIRECT");
        }

        var item = items[0];
        var adapted = XrayConfigAdapter.Adapt(item.Source,
            new AdapterOptions(2080, "u", "p", 2081, new byte[16], "hash"));
        var routing = item.Source["routing"] as JsonObject;
        var sourceTags = ((item.Source["inbounds"] as JsonArray) ?? [])
            .OfType<JsonObject>()
            .Select(inbound => inbound["tag"]?.GetValue<string>())
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag!)
            .ToList();

        var converted = XrayRuleConverter.Convert(
            routing!["rules"]!.AsArray(), adapted.Plan.MainTag, MihomoConfigGenerator.ProxyName,
            adapted.OutboundProtocols, item.UserRulesMarker,
            sourceInboundTags: sourceTags,
            domainStrategy: routing["domainStrategy"]?.GetValue<string>());

        await Assert.That(converted.Report.Incomplete).IsFalse();
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(1);
        await Assert.That(converted.Report.Skipped[0]).Contains("inboundTag [dnsapp]");
        await Assert.That(converted.Lines.Count).IsGreaterThan(200);
        await Assert.That(converted.Lines).Contains("DST-PORT,6881-6999,DIRECT");
        await Assert.That(converted.Lines.Any(line => line.StartsWith("PROCESS-NAME-REGEX,(?-i)(?i)^qbittorrent", StringComparison.Ordinal) && line.EndsWith(",DIRECT", StringComparison.Ordinal))).IsTrue();
        await Assert.That(converted.Lines.Any(line => line.StartsWith("PROCESS-NAME-REGEX,(?-i)(?i)^transmission", StringComparison.Ordinal) && line.EndsWith(",DIRECT", StringComparison.Ordinal))).IsTrue();
        await Assert.That(converted.Lines.Any(line => line.StartsWith("PROCESS-NAME-REGEX,(?-i)(?i)^uTorrent", StringComparison.Ordinal) && line.EndsWith(",DIRECT", StringComparison.Ordinal))).IsTrue();
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
        // Fixture uses IPIfNonMatch + explicit catch-all: pass 2 is unreachable and
        // IP/GEOIP rules keep no-resolve, as Xray does.
        await Assert.That(converted.Lines.Any(line => line.StartsWith("IP-CIDR,", StringComparison.Ordinal) && line.EndsWith(",no-resolve", StringComparison.Ordinal))).IsTrue();
        await Assert.That(converted.Lines.Any(line => line.StartsWith("GEOIP,", StringComparison.Ordinal) && line.EndsWith(",no-resolve", StringComparison.Ordinal))).IsTrue();
        await Assert.That(converted.Report.Warnings.Any(warning => warning.Contains("explicit catch-all", StringComparison.Ordinal))).IsTrue();

        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
        await Assert.That(yaml).Contains("PROCESS-NAME,xray,DIRECT");

        Skip.When(!File.Exists(mihomo), "Mihomo binary is not installed.");
        var temp = Path.Combine(Path.GetTempPath(), $"v2flashl-fixture-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(temp, yaml);
        try
        {
            using var process = Process.Start(new ProcessStartInfo(mihomo)
            {
                ArgumentList = { "-t", "-d", Path.GetDirectoryName(mihomo)!, "-f", temp },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Assert.That(process.ExitCode).IsEqualTo(0).Because(stdout + stderr);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static BridgePlan Plan() => new(2080, "u", "p", 2081,
        Convert.ToBase64String(Enumerable.Range(1, 16).Select(x => (byte)x).ToArray()),
        "proxy", "vless", "hash");
}
