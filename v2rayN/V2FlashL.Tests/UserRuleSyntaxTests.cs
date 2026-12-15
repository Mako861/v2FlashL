using V2FlashL.Core;

namespace V2FlashL.Tests;

public class UserRuleSyntaxTests
{
    [Test]
    public async Task TokenizesRuleTypeValuePolicyAndFlagSpans()
    {
        const string line = "  IP-CIDR,10.0.0.0/8,DIRECT,no-resolve  ";
        var spans = UserRuleSyntax.Tokenize(line);

        await Assert.That(spans.Select(s => s.Kind).SequenceEqual(new[]
        {
            UserRuleTokenKind.RuleType,
            UserRuleTokenKind.Value,
            UserRuleTokenKind.PolicyDirect,
            UserRuleTokenKind.Flag,
        })).IsTrue();
        await Assert.That(line.Substring(spans[0].Start, spans[0].Length)).IsEqualTo("IP-CIDR");
        await Assert.That(line.Substring(spans[1].Start, spans[1].Length)).IsEqualTo("10.0.0.0/8");
        await Assert.That(line.Substring(spans[2].Start, spans[2].Length)).IsEqualTo("DIRECT");
        await Assert.That(line.Substring(spans[3].Start, spans[3].Length)).IsEqualTo("no-resolve");
    }

    [Test]
    [Arguments("DIRECT", UserRuleTokenKind.PolicyDirect)]
    [Arguments("direct", UserRuleTokenKind.PolicyDirect)]
    [Arguments("REJECT", UserRuleTokenKind.PolicyReject)]
    [Arguments("block", UserRuleTokenKind.PolicyReject)]
    [Arguments("PROXY", UserRuleTokenKind.PolicyProxy)]
    [Arguments("XRAY", UserRuleTokenKind.PolicyProxy)]
    [Arguments("→ Xray", UserRuleTokenKind.PolicyProxy)]
    public async Task MapsPoliciesToSemanticTokenKinds(string policy, UserRuleTokenKind expected)
    {
        var spans = UserRuleSyntax.Tokenize($"DOMAIN,example.com,{policy}");
        await Assert.That(spans.Single(s => s.Kind != UserRuleTokenKind.RuleType && s.Kind != UserRuleTokenKind.Value).Kind).IsEqualTo(expected);
    }

    [Test]
    public async Task CommentsAndDisabledRulesKeepTheirWholeLine()
    {
        var comment = UserRuleSyntax.Tokenize("# my comment, with comma");
        await Assert.That(comment.Single().Kind).IsEqualTo(UserRuleTokenKind.Comment);

        var slashComment = UserRuleSyntax.Tokenize("// another comment");
        await Assert.That(slashComment.Single().Kind).IsEqualTo(UserRuleTokenKind.Comment);

        var disabled = UserRuleSyntax.Tokenize("# off: DOMAIN-SUFFIX,example.com,PROXY");
        await Assert.That(disabled).Count().IsEqualTo(2);
        await Assert.That(disabled[0].Kind).IsEqualTo(UserRuleTokenKind.DisabledPrefix);
        await Assert.That(disabled[1].Kind).IsEqualTo(UserRuleTokenKind.DisabledRule);

        // A comment that merely starts with "off" is not a disabled rule.
        var commentWithOff = UserRuleSyntax.Tokenize("# offer");
        await Assert.That(commentWithOff.Single().Kind).IsEqualTo(UserRuleTokenKind.Comment);
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public async Task BlankLinesProduceNoSpans(string line)
    {
        await Assert.That(UserRuleSyntax.Tokenize(line)).IsEmpty();
    }

    [Test]
    [Arguments("UNKNOWN-TYPE,value,DIRECT")]
    [Arguments("DOMAIN,value")]
    [Arguments("DOMAIN,,DIRECT")]
    [Arguments("DOMAIN,value,MAYBE")]
    public async Task MalformedRulesAreMarkedInvalid(string line)
    {
        var spans = UserRuleSyntax.Tokenize(line);
        await Assert.That(spans).Count().IsEqualTo(1);
        await Assert.That(spans[0].Kind).IsEqualTo(UserRuleTokenKind.Invalid);
    }

    [Test]
    public async Task UnknownFlagIsMarkedInvalidWithoutInvalidatingTheRule()
    {
        var spans = UserRuleSyntax.Tokenize("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve,foo");
        await Assert.That(spans.Select(s => s.Kind).SequenceEqual(new[]
        {
            UserRuleTokenKind.RuleType,
            UserRuleTokenKind.Value,
            UserRuleTokenKind.PolicyDirect,
            UserRuleTokenKind.Flag,
            UserRuleTokenKind.Invalid,
        })).IsTrue();
    }

    [Test]
    public async Task NoResolveIsRejectedOnNonIpMatchersButRuntimeKeepsThePolicy()
    {
        // Mihomo treats a trailing token as target for regex/logic rules; allowing
        // no-resolve on PROCESS-*-REGEX/DOMAIN-REGEX would corrupt the rule.
        foreach (var (line, policy) in new[]
        {
            ("DOMAIN-REGEX,^test$,DIRECT,no-resolve", "DIRECT"),
            ("PROCESS-NAME-REGEX,^curl$,PROXY,no-resolve", "PROXY"),
            ("DOMAIN,example.com,DIRECT,no-resolve", "DIRECT"),
            ("DOMAIN,example.com,REJECT,unknown", "REJECT"),
        })
        {
            var entries = UserRulesDocument.Parse(line, "→ Xray");
            var entry = entries.Single();
            var errorText = entry.Error!;
            await Assert.That(errorText.Contains("no-resolve", StringComparison.Ordinal) || errorText.Contains("флаг", StringComparison.Ordinal)).IsTrue();

            if (line.StartsWith("DOMAIN-REGEX", StringComparison.Ordinal) || line.StartsWith("PROCESS-NAME-REGEX", StringComparison.Ordinal))
            {
                // For regex types the trailing token is the policy target in
                // Mihomo, so "...,DIRECT,no-resolve" is genuinely ambiguous and
                // must be skipped at runtime rather than guessed.
                await Assert.That(UserRuleTextParser.Parse(line, "→ Xray")).IsEmpty();
                continue;
            }
            // Old saved non-regex text keeps its policy at runtime: the flag is
            // dropped (backward compatible), not the whole rule.
            var runtime = UserRuleTextParser.Parse(line, "→ Xray").Single();
            await Assert.That(runtime.Policy).IsEqualTo(policy);
            await Assert.That(runtime.Flags).IsEmpty();
        }
        await Assert.That(UserRuleSyntax.Tokenize("PROCESS-NAME-REGEX,^curl$,PROXY,no-resolve").Last().Kind).IsEqualTo(UserRuleTokenKind.Invalid);
        await Assert.That(UserRuleTextParser.Parse("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", "→ Xray").Single().Flags).Contains("no-resolve");
        await Assert.That(UserRuleTextParser.Parse("GEOIP,private,DIRECT,no-resolve", "→ Xray").Single().Flags).Contains("no-resolve");
    }

    [Test]
    public async Task RegexRulesUseLastCommaAsPolicyAndAllowCommasInTheBody()
    {
        foreach (var (line, expectedValue, expectedPolicy) in new[]
        {
            ("DOMAIN-REGEX,^a{1,2}$,DIRECT", "^a{1,2}$", "DIRECT"),
            ("PROCESS-NAME-REGEX,^x,no-resolve$,PROXY", "^x,no-resolve$", "PROXY"),
            ("PROCESS-PATH-REGEX,^/usr/bin/a,b$,REJECT", "^/usr/bin/a,b$", "REJECT"),
        })
        {
            var entry = UserRulesDocument.Parse(line, "→ Xray").Single();
            await Assert.That(entry.Kind).IsEqualTo(UserRuleEntryKind.Rule);
            await Assert.That(entry.Error).IsNull();
            await Assert.That(entry.Rule!.Value).IsEqualTo(expectedValue);
            await Assert.That(entry.Rule.Policy).IsEqualTo(expectedPolicy);

            var runtime = UserRuleTextParser.Parse(line, "→ Xray").Single();
            await Assert.That(runtime.Value).IsEqualTo(expectedValue);
            await Assert.That(runtime.Policy).IsEqualTo(expectedPolicy == "PROXY" ? "→ Xray" : expectedPolicy);

            var serialized = UserRulesDocument.Serialize([entry]);
            var reparsed = UserRulesDocument.Parse(serialized, "→ Xray").Single();
            await Assert.That(reparsed.Error).IsNull();
            await Assert.That(reparsed.Rule!.Value).IsEqualTo(expectedValue);

            var spans = UserRuleSyntax.Tokenize(line);
            await Assert.That(spans.Select(s => s.Kind).SequenceEqual(new[]
            {
                UserRuleTokenKind.RuleType,
                UserRuleTokenKind.Value,
                expectedPolicy == "DIRECT" ? UserRuleTokenKind.PolicyDirect : expectedPolicy == "REJECT" ? UserRuleTokenKind.PolicyReject : UserRuleTokenKind.PolicyProxy,
            })).IsTrue();
            await Assert.That(line.Substring(spans[1].Start, spans[1].Length)).IsEqualTo(expectedValue);
        }
    }

    [Test]
    public async Task RegexWithWhitespaceAroundCommaIsRejectedInsteadOfChanged()
    {
        foreach (var line in new[] { "DOMAIN-REGEX,^a, b$,DIRECT", "PROCESS-NAME-REGEX,^x ,y$,PROXY" })
        {
            var entry = UserRulesDocument.Parse(line, "→ Xray").Single();
            await Assert.That(entry.Error!).Contains("пробелы");
            await Assert.That(UserRuleTextParser.Parse(line, "→ Xray")).IsEmpty();
        }
    }

    [Test]
    public async Task InvalidOffLineIsIdempotentUnderFormatting()
    {
        var first = UserRulesDocument.Parse("# off: bad", "→ Xray").Single();
        await Assert.That(first.Kind).IsEqualTo(UserRuleEntryKind.Invalid);
        await Assert.That(first.Error!).Contains("выключенное правило");

        var text1 = UserRulesDocument.Serialize([first]);
        var second = UserRulesDocument.Parse(text1, "→ Xray").Single();
        var text2 = UserRulesDocument.Serialize([second]);
        await Assert.That(text2).IsEqualTo(text1);
        await Assert.That(text1.Trim()).IsEqualTo("# off: bad");
    }

    [Test]
    public async Task UnknownFlagIsReportedAndNeverSilentlyDropped()
    {
        var entries = UserRulesDocument.Parse("DOMAIN,example.com,DIRECT,foo", "→ Xray");
        var entry = entries.Single();
        await Assert.That(entry.Kind).IsEqualTo(UserRuleEntryKind.Rule);
        await Assert.That(entry.Error!).Contains("no-resolve");
        await Assert.That(UserRulesDocument.Serialize(entries)).Contains(",foo");

        // Runtime keeps the policy and only drops the unsupported flag; the editor
        // still refuses to save the line while the unknown flag is present.
        var runtime = UserRuleTextParser.Parse("DOMAIN,example.com,DIRECT,foo", "→ Xray").Single();
        await Assert.That(runtime.Policy).IsEqualTo("DIRECT");
        await Assert.That(runtime.Flags).IsEmpty();
        await Assert.That(UserRuleTextParser.Parse("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", "→ Xray").Single().Flags).Contains("no-resolve");
    }

    [Test]
    public async Task ParsedEntriesCarryOneBasedLineNumbers()
    {
        const string text = """
            # comment
            DOMAIN,ok.test,DIRECT

            not a rule
            IP-CIDR,10.0.0.0/8,DIRECT,no-resolve
            """;
        var entries = UserRulesDocument.Parse(text, "→ Xray");
        await Assert.That(entries.Select(e => e.LineNumber).SequenceEqual(new[] { 1, 2, 4, 5 })).IsTrue();
        await Assert.That(entries.Single(e => e.Kind == UserRuleEntryKind.Invalid).LineNumber).IsEqualTo(4);
    }
}
