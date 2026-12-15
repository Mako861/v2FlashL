using System.Diagnostics;
using System.Text.Json.Nodes;
using ServiceLib.Manager;
using ServiceLib.Models.Configs;
using V2FlashL.Core;
using YamlDotNet.RepresentationModel;

namespace V2FlashL.Tests;

public class CoreTests
{
    // Synthetic subscription fixtures; tests must not use a local export or real account data.
    private const string SamplePayload = """
        [
          {
            "remarks": "🇩🇪 Synthetic VLESS profile",
            "inbounds": [{"protocol":"tun"}],
            "outbounds": [{"tag":"proxy","protocol":"vless"},{"tag":"direct","protocol":"freedom"}],
            "routing": {"rules":[{"type":"field","domain":["geosite:private"],"outboundTag":"direct"}]}
          },
          {"remarks":"Synthetic Hysteria profile","outbounds":[{"tag":"proxy","protocol":"hysteria"}]},
          {"remarks":"Synthetic Shadowsocks profile","outbounds":[{"tag":"proxy","protocol":"shadowsocks"}]}
        ]
        """;

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task StoppingOrCancellingInvalidatesQueuedLoad(bool useCoreStop, bool shutdown)
    {
        var manager = new CoreManager();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        await manager.Init(new Config(), async (_, _) =>
        {
            if (Interlocked.Increment(ref reports) != 1) return;
            firstEntered.TrySetResult();
            await releaseFirst.Task;
        });

        var first = manager.LoadCore(null, null);
        Task<bool> next;
        Task stop;
        try
        {
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // A new load is queued behind the first one; cancellation must
            // invalidate its generation before it can enter the lifecycle gate.
            next = manager.LoadCore(null, null);
            if (useCoreStop) stop = manager.CoreStop();
            else
            {
                if (shutdown) manager.BeginShutdown();
                else manager.CancelPendingLoad();
                stop = Task.CompletedTask;
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
        }
        await Assert.That(await first).IsFalse();
        await Assert.That(await next).IsFalse();
        await stop;
        if (shutdown) await Assert.That(await manager.LoadCore(null, null)).IsFalse();
        await Assert.That(reports).IsEqualTo(1);
        await Assert.That(manager.IsManagedCoreRunning).IsFalse();
    }

    [Test]
    public async Task ParseSample()
    {
        var items = XrayPayloadParser.Parse(SamplePayload);
        await Assert.That(items).Count().IsEqualTo(3);
        await Assert.That(items[0].Remarks).IsEqualTo("🇩🇪 Synthetic VLESS profile");
        await Assert.That(items[0].MainOutboundTag).IsEqualTo("proxy");
        await Assert.That(items.Select(x => x.MainOutboundProtocol).Distinct()).Contains("vless");
        await Assert.That(items.Select(x => x.MainOutboundProtocol).Distinct()).Contains("hysteria");
        await Assert.That(items.Select(x => x.MainOutboundProtocol).Distinct()).Contains("shadowsocks");
    }

    [Test]
    public async Task AdaptFirstItemWithoutMutatingSource()
    {
        var item = XrayPayloadParser.Parse(SamplePayload)[0];
        var before = item.Source.ToJsonString();
        var adapted = XrayConfigAdapter.Adapt(item.Source, Options(item.SourceHash));
        var inbounds = adapted.Config["inbounds"]!.AsArray();
        await Assert.That(inbounds).Count().IsEqualTo(1);
        await Assert.That(inbounds[0]!["protocol"]!.GetValue<string>()).IsEqualTo("socks");
        await Assert.That(inbounds.Any(x => x?["protocol"]?.GetValue<string>() == "tun")).IsFalse();
        await Assert.That(adapted.Config["outbounds"]!.AsArray().Any(x => x?["tag"]?.GetValue<string>() == "v2fl-protect")).IsTrue();
        var sockopt = adapted.Config["outbounds"]![0]!["streamSettings"]!["sockopt"]!;
        await Assert.That(sockopt["dialerProxy"]!.GetValue<string>()).IsEqualTo("v2fl-protect");
        await Assert.That(sockopt["domainStrategy"]!.GetValue<string>()).IsEqualTo("AsIs");
        await Assert.That(adapted.Config["routing"]!["rules"]!.AsArray()).Count().IsEqualTo(1);
        await Assert.That(item.Source.ToJsonString()).IsEqualTo(before);
    }

    [Test]
    public async Task GenerateValidMihomoYaml()
    {
        var item = XrayPayloadParser.Parse(SamplePayload)[0];
        var adapted = XrayConfigAdapter.Adapt(item.Source, Options(item.SourceHash));
        var converted = XrayRuleConverter.Convert(item.Source["routing"]!["rules"]!.AsArray(), "proxy", MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new(adapted.Plan, converted, [new("DOMAIN", "example.test", "DIRECT")], ServerDomainsOrIps: ["server.example", "203.0.113.1"]));
        await Assert.That(yaml).Contains("tun:");
        await Assert.That(yaml).Contains("v2fl-protect");
        await Assert.That(yaml).Contains("type: socks5");
        await Assert.That(yaml).Contains("proxy: DIRECT");
        await Assert.That(yaml).Contains("MATCH,→ Xray");
        await Assert.That(yaml).Contains("GEOSITE,private");
        await Assert.That(yaml).Contains("auto-route: true");
        await Assert.That(yaml).Contains("tcp://any:53");
        await Assert.That(yaml).Contains("fake-ip-range: '198.18.0.1/16'");
        await Assert.That(yaml).DoesNotContain("IP-CIDR,1.1.1.1/32,DIRECT");
        await Assert.That(yaml).DoesNotContain("(DST-PORT,53)),DIRECT");
        await Assert.That(yaml).DoesNotContain("(DST-PORT,853)),DIRECT");
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        await Assert.That(stream.Documents).Count().IsEqualTo(1);
    }

    [Test]
    public async Task MarkerIsRemovedFromXrayAndUserRulesInserted()
    {
        var source = JsonNode.Parse("""
        {"remarks":"test","inbounds":[{"protocol":"tun"}],"outbounds":[{"tag":"proxy","protocol":"vless"}],"routing":{"rules":[
          {"type":"field","domain":["domain:before.test"],"outboundTag":"proxy"},
          {"type":"field","ruleTag":"USER_CUSTOM_RULES_START","outboundTag":"proxy"},
          {"type":"field","ruleTag":"USER_CUSTOM_RULES_END","outboundTag":"proxy"}
        ]}}
        """)!.AsObject();
        var parsed = XrayPayloadParser.Parse(source.ToJsonString())[0];
        await Assert.That(parsed.UserRulesMarker).IsNotNull();
        await Assert.That(parsed.UserRulesMarker!.IsRange).IsTrue();
        var adapted = XrayConfigAdapter.Adapt(source, Options(parsed.SourceHash));
        await Assert.That(adapted.Config.ToJsonString()).DoesNotContain("USER_CUSTOM_RULES");
        var converted = XrayRuleConverter.Convert(source["routing"]!["rules"]!.AsArray(), "proxy", MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new(adapted.Plan, converted, [new("DOMAIN", "inserted.test", "DIRECT")]));
        await Assert.That(yaml).Contains("DOMAIN,inserted.test,DIRECT");
        await Assert.That(converted.Lines.Count(x => x == "# __V2FL_USER_RULES__")).IsEqualTo(1);
        await Assert.That(yaml.Split("#region v2Flux user rules").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task AdaptHysteriaItem()
    {
        var item = XrayPayloadParser.Parse(SamplePayload).Single(x => x.MainOutboundProtocol == "hysteria");
        await Assert.That(item.MainOutboundProtocol).IsEqualTo("hysteria");
        var adapted = XrayConfigAdapter.Adapt(item.Source, Options(item.SourceHash));
        await Assert.That(adapted.Plan.MainProtocol).IsEqualTo("hysteria");
        await Assert.That(adapted.Config["outbounds"]![0]!["streamSettings"]!["sockopt"]!["dialerProxy"]!.GetValue<string>()).IsEqualTo("v2fl-protect");
    }

    [Test]
    public async Task RejectsServiceMainOutbound()
    {
        var source = JsonNode.Parse("""{"outbounds":[{"tag":"proxy","protocol":"freedom"}]}""")!.AsObject();
        await Assert.That(() => XrayConfigAdapter.Adapt(source, Options("hash"))).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ConverterSupportsFieldsAndReportsSkippedRules()
    {
        var rules = JsonNode.Parse("""
        [{"ruleTag":"mixed","domain":["geosite:test","domain:example.com","full:full.example","regexp:^rx$","keyword:key"],"ip":["geoip:private","10.0.0.0/8","2001:db8::/32"],"port":"443","network":"tcp,udp","process":["name:app","path:/bin/app","regexp:^app$","path-regexp:^/bin/","wildcard:app*","path-wildcard:/bin/*","legacy.exe"],"outboundTag":"proxy"},
         {"ruleTag":"bad","inboundTag":["x"],"outboundTag":"unknown"}]
        """)!.AsArray();
        var converted = XrayRuleConverter.Convert(rules, "proxy", MihomoConfigGenerator.ProxyName);
        var joined = string.Join('\n', converted.Lines);
        await Assert.That(joined).Contains("GEOSITE,test");
        await Assert.That(joined).Contains("IP-CIDR,10.0.0.0/8,no-resolve");
        await Assert.That(joined).Contains("IP-CIDR6,2001:db8::/32,no-resolve");
        await Assert.That(joined).Contains("DST-PORT,443");
        await Assert.That(joined).DoesNotContain("NETWORK,TCP");
        await Assert.That(joined).Contains("PROCESS-PATH,/bin/app");
        await Assert.That(joined).Contains("AND,((OR,((GEOSITE,test),(DOMAIN-SUFFIX,example.com)");
        await Assert.That(joined).Contains("(OR,((GEOIP,private,no-resolve),(IP-CIDR,10.0.0.0/8,no-resolve)");
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(1);
    }

    [Test]
    public async Task AdaptedXrayConfigPassesXrayValidationWhenAvailable()
    {
        var binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../_ai_tmp/bin/xray"));
        Skip.When(!File.Exists(binary), "Xray validation binary not installed.");
        var source = JsonNode.Parse("""
        {"outbounds":[{"tag":"proxy","protocol":"vless","settings":{"vnext":[{"address":"127.0.0.1","port":443,"users":[{"id":"b831381d-6324-4d53-ad4f-8cda48b30811","encryption":"none"}]}]}}]}
        """)!.AsObject();
        var adapted = XrayConfigAdapter.Adapt(source, Options("synthetic"));
        var temp = Path.Combine(Path.GetTempPath(), $"v2flashl-xray-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(temp, adapted.Config.ToJsonString());
            using var process = Process.Start(new ProcessStartInfo(binary, $"run -test -c {temp}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                Environment = { ["XRAY_LOCATION_ASSET"] = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../_ai_tmp/bin")) },
            })!;
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Assert.That(process.ExitCode).IsEqualTo(0).Because($"xray validation failed: {output} {error}");
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Test]
    public async Task GeneratedYamlPassesMihomoValidationWhenAvailable()
    {
        var executable = OperatingSystem.IsWindows() ? "mihomo.exe" : "mihomo";
        var binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../_ai_tmp/bin", executable));
        Skip.When(!File.Exists(binary), "Mihomo validation binary not installed.");
        var item = XrayPayloadParser.Parse(SamplePayload)[0];
        var adapted = XrayConfigAdapter.Adapt(item.Source, Options(item.SourceHash));
        var routing = item.Source["routing"]!["rules"]!.DeepClone().AsArray();
        routing.Insert(0, JsonNode.Parse("""{"ip":["203.0.113.15","2001:db8::15"],"outboundTag":"proxy"}"""));
        routing.Insert(1, new JsonObject { ["domain"] = "regexp:^Check\\($", ["outboundTag"] = "proxy" });
        routing.Insert(2, new JsonObject { ["process"] = @"path-regexp:C:\Program Files (x86)\Game\app.exe", ["outboundTag"] = "proxy" });
        var converted = XrayRuleConverter.Convert(routing, "proxy", MihomoConfigGenerator.ProxyName, adapted.OutboundProtocols);
        var userRules = UserRuleTextParser.Parse(@"PROCESS-NAME-REGEX,F:\SteamLibrary\steamapps\common\MechaBREAK,PROXY", MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new(adapted.Plan, converted, userRules));
        var temp = Path.Combine(Path.GetTempPath(), $"v2flashl-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(temp, yaml);
            using var process = Process.Start(new ProcessStartInfo(binary)
            {
                ArgumentList = { "-t", "-f", temp },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Assert.That(process.ExitCode).IsEqualTo(0).Because($"mihomo validation failed: {await outputTask} {await errorTask}");
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static ConvertedRules ConvertRules(string rules) => XrayRuleConverter.Convert(JsonNode.Parse(rules)!.AsArray(), "remote", MihomoConfigGenerator.ProxyName);

    private static BridgePlan Plan() => XrayConfigAdapter.Adapt(JsonNode.Parse("""{"outbounds":[{"protocol":"vless","tag":"remote"}]}""")!.AsObject(), Options("hash")).Plan;

    [Test]
    public async Task GeneratedConfigPinsGlobalSelectorToXray()
    {
        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(), ConvertRules("[]")));
        var globalGroups = yaml.Split("name: GLOBAL", StringSplitOptions.None).Length - 1;
        await Assert.That(globalGroups).IsEqualTo(1);
        await Assert.That(yaml).Contains("proxy-groups:");
        await Assert.That(yaml).Contains($"      - '{MihomoConfigGenerator.ProxyName}'");
        await Assert.That(yaml).Contains($"MATCH,{MihomoConfigGenerator.ProxyName}");
    }

    [Test]
    public async Task GeneratedConfigHasNoDirectFallbackGroupSoBridgeFailureCannotBypassXray()
    {
        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(),
            ConvertRules("""[{"domain":"full:example.test","outboundTag":"remote"}]""")));
        var groups = yaml.Split("proxy-groups:", 2)[1].Split("dns:", 2)[0];
        // Only a select group pinned to the loopback SOCKS5 bridge. If Xray is
        // stopped during a profile switch, connections fail instead of falling
        // back to DIRECT.
        await Assert.That(groups).Contains("type: select");
        await Assert.That(groups).Contains(MihomoConfigGenerator.ProxyName);
        await Assert.That(groups).DoesNotContain("type: fallback");
        await Assert.That(groups).DoesNotContain("type: url-test");
        await Assert.That(groups).DoesNotContain("type: load-balance");
        await Assert.That(yaml).Contains("type: socks5");
        await Assert.That(yaml).Contains("server: 127.0.0.1");
        await Assert.That(yaml.TrimEnd().EndsWith($"'MATCH,{MihomoConfigGenerator.ProxyName}'")).IsTrue();
    }

    [Test]
    public async Task RoutingFallbackUsesLastCatchAllAndNeverBypassesEmptyRouting()
    {
        var cases = new[] {
            ("[]", MihomoMode.Rule, "→ Xray"),
            ("""[{"network":"tcp,udp","outboundTag":"block"}]""", MihomoMode.Rule, "REJECT"),
            ("""[{"port":"443","outboundTag":"remote"}]""", MihomoMode.Rule, "→ Xray"),
            ("""[{"network":"tcp,udp","outboundTag":"direct"}]""", MihomoMode.Global, "→ Xray") };
        foreach (var (rules, mode, expected) in cases)
        {
            var yaml = MihomoConfigGenerator.Generate(new(Plan(), ConvertRules(rules), Mode: mode));
            await Assert.That(yaml.TrimEnd().EndsWith($"'MATCH,{expected}'")).IsTrue();
        }
    }

    [Test]
    public async Task CatchAllBeforeTrailingUserMarkerIsPreserved()
    {
        var rules = JsonNode.Parse("""
        [{"type":"field","network":"tcp,udp","outboundTag":"direct"},
         {"type":"field","ruleTag":"USER_CUSTOM_RULES_END","outboundTag":"direct"}]
        """)!.AsArray();
        var converted = XrayRuleConverter.Convert(rules, "proxy", MihomoConfigGenerator.ProxyName);
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(), converted));
        await Assert.That(yaml).Contains("MATCH,DIRECT");
    }

    private static BridgePlan AdaptedPlan() => new(2080, "u", "p", 2081,
        Convert.ToBase64String(Enumerable.Range(1, 16).Select(x => (byte)x).ToArray()),
        "proxy", "vless", "hash");

    [Test]
    public async Task GlobalModeOmitsSubscriptionRulesAndUsesXrayFallback()
    {
        var rules = JsonNode.Parse("""[{"type":"field","domain":["domain:direct.example"],"outboundTag":"direct"}]""")!.AsArray();
        var converted = XrayRuleConverter.Convert(rules, "proxy", MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(), converted,
            [new("DOMAIN", "user.example", "DIRECT")], MihomoMode.Global));
        await Assert.That(yaml).DoesNotContain("direct.example");
        await Assert.That(yaml).DoesNotContain("user.example");
        await Assert.That(yaml).Contains($"MATCH,{MihomoConfigGenerator.ProxyName}");
    }

    [Test]
    public async Task GlobalModeAppliesOnlyActiveGlobalUserRulesBeforeXrayFallback()
    {
        var globalRules = UserRuleTextParser.Parse("""
            DOMAIN-SUFFIX,example.ru,DIRECT
            GEOSITE,category-ru,DIRECT
            GEOIP,RU,DIRECT
            """, MihomoConfigGenerator.ProxyName);
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), ConvertRules("[]"),
            Mode: MihomoMode.Global,
            GlobalUserRules: [.. globalRules, new("DOMAIN", "disabled.test", "DIRECT", Enabled: false)]));

        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = (YamlMappingNode)stream.Documents.Single().RootNode;
        var rules = ((YamlSequenceNode)root.Children[new YamlScalarNode("rules")]).Children
            .Cast<YamlScalarNode>().Select(node => node.Value).ToArray();
        var expected = new[]
        {
            "DOMAIN-SUFFIX,example.ru,DIRECT",
            "GEOSITE,category-ru,DIRECT",
            "GEOIP,RU,DIRECT",
            $"MATCH,{MihomoConfigGenerator.ProxyName}",
        };
        // v2FlashL emulates Global using Mihomo's rule mode and a proxy fallback.
        await Assert.That(((YamlScalarNode)root.Children[new YamlScalarNode("mode")]).Value).IsEqualTo("rule");
        await Assert.That(rules[^expected.Length..].SequenceEqual(expected)).IsTrue();
        await Assert.That(yaml).DoesNotContain("disabled.test");
        await Assert.That(yaml).Contains("#region v2Flux global rules");
        await Assert.That(yaml).Contains("# v2Flux global rules: 3 active");
    }

    [Test]
    public async Task DefaultGlobalRulesSeedRussianBypassFromFirstLaunch()
    {
        var item = new V2FlashLItem();

        await Assert.That(item.GlobalRulesText).Contains("GEOSITE,category-ru,DIRECT");
        await Assert.That(item.GlobalRulesText).Contains("GEOIP,RU,DIRECT");
        await Assert.That(item.GlobalRulesDefaultSeeded).IsFalse();

        var parsed = UserRuleTextParser.Parse(item.GlobalRulesText, MihomoConfigGenerator.ProxyName);
        await Assert.That(parsed.Count(x => x.Enabled)).IsEqualTo(2);
    }

    [Test]
    public async Task RuleModeIgnoresGlobalUserRules()
    {
        var input = new MihomoGenerationInput(Plan(), ConvertRules("[]"),
            [new("DOMAIN", "rule.test", "DIRECT")], Mode: MihomoMode.Rule);
        var yaml = MihomoConfigGenerator.Generate(input with
        {
            GlobalUserRules = [new("DOMAIN-SUFFIX", "example.ru", "DIRECT")],
        });

        await Assert.That(yaml).Contains("DOMAIN,rule.test,DIRECT");
        await Assert.That(yaml).IsEqualTo(MihomoConfigGenerator.Generate(input));
    }

    [Test]
    public async Task EmptyGlobalUserRulesDoNotChangeGlobalConfig()
    {
        var input = new MihomoGenerationInput(Plan(), ConvertRules("[]"), Mode: MihomoMode.Global);
        var baseline = MihomoConfigGenerator.Generate(input);
        var empty = MihomoConfigGenerator.Generate(input with { GlobalUserRules = [] });
        var disabled = MihomoConfigGenerator.Generate(input with
        {
            GlobalUserRules = [new("DOMAIN-SUFFIX", "example.ru", "DIRECT", Enabled: false)],
        });

        await Assert.That(baseline).DoesNotContain("#region v2Flux global rules");
        await Assert.That(empty).IsEqualTo(baseline);
        await Assert.That(disabled).IsEqualTo(baseline);
    }

    [Test]
    public async Task UnsupportedConjunctsAndAmbiguousValuesDiscardTheWholeRule()
    {
        foreach (var matcher in new[] { "source", "sourcePort", "protocol", "inboundTag", "attrs", "user", "level", "balancerTag", "futureMatcher" })
        {
            var rule = new JsonObject { [matcher] = "unknown", ["domain"] = "full:test.example", ["outboundTag"] = "direct" };
            var converted = ConvertRules(new JsonArray(rule).ToJsonString());
            await Assert.That(converted.HasRules).IsFalse();
            await Assert.That(converted.CatchAllPolicy).IsNull();
            await Assert.That(converted.Report.Skipped).Count().IsEqualTo(1);
        }
        var bad = ConvertRules("""[{"domain":"ext:db:x","outboundTag":"direct"},{"domain":"keyword:a,b","outboundTag":"direct"},{"process":"name:a,b","outboundTag":"direct"},{"ip":"ext:db:x","outboundTag":"direct"}]""");
        await Assert.That(bad.Lines).IsEmpty();
        await Assert.That(bad.Report.Skipped).Count().IsEqualTo(4);
        var ports = ConvertRules("""[{"port":"53, 80,1000-1003","outboundTag":"remote"}]""");
        await Assert.That(ports.Lines.SequenceEqual(new[] { "DST-PORT,53,→ Xray", "DST-PORT,80,→ Xray", "DST-PORT,1000-1003,→ Xray" })).IsTrue();
    }

    [Test]
    [Arguments("regexp", "PROCESS-PATH-REGEX", @"F:\SteamLibrary\MechaBREAK.exe", @"(?-i)F:\\SteamLibrary\\MechaBREAK\.exe")]
    [Arguments("path-regexp", "PROCESS-PATH-REGEX", @"C:/Program Files (x86)/app.exe", @"(?-i)C:/Program\ Files\ \(x86\)/app\.exe")]
    public async Task ProcessRegexConversionEscapesWindowsPathsAndReportsInvalidPatterns(string xrayType, string mihomoType, string path, string expected)
    {
        var rules = new JsonArray(
            new JsonObject { ["process"] = $"{xrayType}:{path}", ["outboundTag"] = "remote" },
            new JsonObject { ["process"] = new JsonArray("name:app.exe", $@"{xrayType}:bad\q"), ["outboundTag"] = "direct" });
        var converted = XrayRuleConverter.Convert(rules, "remote", MihomoConfigGenerator.ProxyName);

        await Assert.That(converted.Lines.Single()).IsEqualTo($"{mihomoType},{expected},{MihomoConfigGenerator.ProxyName}");
        await Assert.That(converted.Report.Skipped.Single()).Contains("Rule 1: invalid or unsafe process regex");
        await Assert.That(converted.Report.Incomplete).IsTrue();
    }

    [Test]
    public async Task SingleFieldValuesBecomeSeparateLinesWhileMultipleFieldsRemainConjunctive()
    {
        var converted = ConvertRules("""
        [{"ruleTag":"domains","domain":["full:first.test","domain:second.test","geosite:third"],"outboundTag":"direct"},
         {"ruleTag":"processes","process":["regexp:^first$","path-regexp:^second$"],"outboundTag":"remote"},
         {"ruleTag":"mixed","domain":["full:a.test","full:b.test"],"port":"80,443","outboundTag":"block"},
         {"network":"tcp,udp","outboundTag":"direct"}]
        """);
        var expected = new[]
        {
            "#region domains",
            "DOMAIN,first.test,DIRECT",
            "DOMAIN-SUFFIX,second.test,DIRECT",
            "GEOSITE,third,DIRECT",
            "#endregion domains",
            "#region processes",
            "PROCESS-NAME-REGEX,(?-i)^first$,→ Xray",
            "PROCESS-PATH-REGEX,(?-i)^second$,→ Xray",
            "#endregion processes",
            "#region mixed",
            "AND,((OR,((DOMAIN,a.test),(DOMAIN,b.test))),(OR,((DST-PORT,80),(DST-PORT,443)))),REJECT",
            "#endregion mixed"
        };
        await Assert.That(converted.Lines.SequenceEqual(expected)).IsTrue();
        await Assert.That(converted.CatchAllPolicy).IsEqualTo("DIRECT");
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
        await Assert.That(yaml).DoesNotContain("NETWORK,TCP");
        await Assert.That(yaml).DoesNotContain("NETWORK,UDP");
    }

    [Test]
    public async Task SingleFieldIpValuesPlacePolicyBeforeNoResolve()
    {
        var converted = ConvertRules("""[{"ruleTag":"ips","ip":["10.0.0.0/8","2001:db8::/32","geoip:private"],"outboundTag":"direct"}]""");
        await Assert.That(converted.Lines.SequenceEqual(new[]
        {
            "#region ips",
            "IP-CIDR,10.0.0.0/8,DIRECT,no-resolve",
            "IP-CIDR6,2001:db8::/32,DIRECT,no-resolve",
            "GEOIP,private,DIRECT,no-resolve",
            "#endregion ips"
        })).IsTrue();
    }

    [Test]
    public async Task RawUserRulesAreParsedAndInserted()
    {
        var rules = UserRuleTextParser.Parse("""
        # comment
        DOMAIN-SUFFIX,example.com,DIRECT
        IP-CIDR,10.0.0.0/8,DIRECT,no-resolve
        PROCESS-NAME,app.exe,PROXY
        DOMAIN,bad.example,UNKNOWN
        """, MihomoConfigGenerator.ProxyName);
        await Assert.That(rules).Count().IsEqualTo(3);
        await Assert.That(rules[0].Type).IsEqualTo("DOMAIN-SUFFIX");
        await Assert.That(rules[0].Policy).IsEqualTo("DIRECT");
        await Assert.That(rules[1].Flags).Contains("no-resolve");
        await Assert.That(rules[2].Policy).IsEqualTo(MihomoConfigGenerator.ProxyName);

        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(), ConvertRules("[]"), rules));
        await Assert.That(yaml).Contains("DOMAIN-SUFFIX,example.com,DIRECT");
        await Assert.That(yaml).Contains("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve");
        await Assert.That(yaml).Contains($"PROCESS-NAME,app.exe,{MihomoConfigGenerator.ProxyName}");
        await Assert.That(yaml).Contains("# v2Flux user rules: 3 active");
        await Assert.That(yaml).Contains("# user-rule-1:");
    }

    [Test]
    [Arguments("PROCESS-NAME-REGEX")]
    [Arguments("PROCESS-PATH-REGEX")]
    public async Task WindowsPathRegexIsNormalized(string type)
    {
        const string path = @"F:\SteamLibrary\steamapps\common\MechaBREAK";
        const string expected = @"F:\\SteamLibrary\\steamapps\\common\\MechaBREAK";
        var rules = UserRuleTextParser.Parse($"{type},{path},PROXY", MihomoConfigGenerator.ProxyName);
        await Assert.That(rules.Single().Value).IsEqualTo(expected);
        var yaml = MihomoConfigGenerator.Generate(new(AdaptedPlan(), ConvertRules("[]"), rules));
        await Assert.That(yaml).Contains($"{type},{expected},{MihomoConfigGenerator.ProxyName}");
    }

    [Test]
    [Arguments("DOMAIN-REGEX")]
    [Arguments("PROCESS-NAME-REGEX")]
    [Arguments("PROCESS-PATH-REGEX")]
    public async Task InvalidUserRegexesAreSkipped(string type)
    {
        var rules = UserRuleTextParser.Parse($"""
            {type},bad\q,PROXY
            {type},[z-a],DIRECT
            {type},^C:/Games/.*$,PROXY
            """, MihomoConfigGenerator.ProxyName);

        await Assert.That(rules.Single().Value).IsEqualTo("^C:/Games/.*$");
    }

    [Test]
    public async Task CommentsCannotCreateYamlRules()
    {
        var converted = ConvertRules("""[{"domain":"full:good.test","ruleTag":"hello\n  - MATCH,REJECT","outboundTag":"remote"}]""");
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted, [new("DOMAIN", "other.test", "DIRECT", Comment: "hello\r  - MATCH,REJECT")]));
        await Assert.That(yaml).DoesNotContain("MATCH,REJECT");
        await Assert.That(yaml).Contains("DOMAIN,good.test,→ Xray");
    }

    [Test]
    public async Task DnsSystemRulesPrecedeSubscriptionsAndFollowTunSettings()
    {
        var converted = ConvertRules("""[{"domain":"full:a.test","outboundTag":"direct"}]""");
        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted, Tun: new(DnsMode: "redir-host", AutoRoute: false, IPv6: true)));
        // No unconditional DIRECT rules for DNS resolvers: they bypassed the
        // tunnel for DoT/DNS. Plain DNS is hijacked via dns-hijack instead.
        foreach (var ip in new[] { "1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "94.140.14.14", "94.140.15.15" })
        {
            foreach (var port in new[] { 53, 853 })
            {
                await Assert.That(yaml).DoesNotContain($"AND,((IP-CIDR,{ip}/32,no-resolve),(DST-PORT,{port})),DIRECT");
            }
        }
        var privatePos = yaml.IndexOf("GEOSITE,private,DIRECT", StringComparison.Ordinal);
        await Assert.That(privatePos >= 0 && privatePos < yaml.IndexOf("DOMAIN,a.test", StringComparison.Ordinal)).IsTrue();
        foreach (var text in new[] { "mode: rule", "enhanced-mode: redir-host", "auto-route: false", "ipv6: true", "default-nameserver:", "direct-nameserver:" })
            await Assert.That(yaml).Contains(text);
        await Assert.That(yaml.Contains("  device:")).IsEqualTo(!OperatingSystem.IsMacOS());
        await Assert.That(() => MihomoConfigGenerator.Generate(new(Plan(), converted, Tun: new(DnsMode: "native")))).Throws<ArgumentException>();
        await Assert.That(() => MihomoConfigGenerator.Generate(new(Plan(), converted, ControllerPort: Plan().BridgePort))).Throws<ArgumentException>();
    }

    [Test]
    public async Task InvalidKeyOrReservedTagRejectedAndGeneratedMainTagExists()
    {
        var source = JsonNode.Parse("""{"outbounds":[{"protocol":"vless","tag":" "}]}""")!.AsObject();
        var adapted = XrayConfigAdapter.Adapt(source, Options("hash"));
        await Assert.That(adapted.Config["outbounds"]![0]!["tag"]!.ToString()).IsEqualTo("proxy");
        await Assert.That(() => XrayConfigAdapter.Adapt(source, Options("hash") with { ProtectKey = new byte[32] })).Throws<ArgumentException>();
        source["outbounds"]!.AsArray().Add(new JsonObject { ["tag"] = "v2fl-protect" });
        await Assert.That(() => XrayConfigAdapter.Adapt(source, Options("hash"))).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ParserAcceptsAppendMarkerAndHashesSortedEscapedProperties()
    {
        await Assert.That(() => XrayPayloadParser.Parse("""{"outbounds":{}}""")).Throws<System.Text.Json.JsonException>();
        var rules = """[{"ruleTag":"USER_CUSTOM_RULES_APPEND"}]""";
        await Assert.That(ConvertRules(rules).Lines).Contains("# __V2FL_USER_RULES__");
        var a = XrayPayloadParser.Parse("""{"outbounds":[{"protocol":"vless"}],"a\"b":true}""")[0];
        var b = XrayPayloadParser.Parse("""{"a\"b":true,"outbounds":[{"protocol":"vless"}]}""")[0];
        await Assert.That(a.SourceHash).IsEqualTo(b.SourceHash);
    }

    [Test]
    public async Task SingleHostIpsProduceValidCidrRulesAndInvalidRulesAreSkipped()
    {
        var converted = ConvertRules("""
        [{"ip":["203.0.113.7","2001:db8::7"],"outboundTag":"remote"},
         {"ip":["203.0.113.8","203.0.113.9/33"],"outboundTag":"direct"},
         {"ip":"2001:db8::bad/129","outboundTag":"direct"},
         {"ip":"999.0.0.1/32","outboundTag":"direct"}]
        """);
        var stream = new YamlStream();
        stream.Load(new StringReader(MihomoConfigGenerator.Generate(new(Plan(), converted))));
        await Assert.That(stream.Documents).Count().IsEqualTo(1);
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var rules = ((YamlSequenceNode)root.Children[new YamlScalarNode("rules")]).Children.Cast<YamlScalarNode>().Select(node => node.Value).ToList();
        await Assert.That(rules).Contains("IP-CIDR,203.0.113.7/32,→ Xray,no-resolve");
        await Assert.That(rules).Contains("IP-CIDR6,2001:db8::7/128,→ Xray,no-resolve");
        await Assert.That(rules.Any(rule => rule!.Contains("203.0.113.8"))).IsFalse();
        await Assert.That(rules[^1]).IsEqualTo("MATCH,→ Xray");
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(3);
        await Assert.That(converted.Report.Skipped.All(reason => reason.Contains("malformed IP/CIDR"))).IsTrue();
        await Assert.That(converted.Report.Incomplete).IsTrue();
    }

    [Test]
    public async Task DomainKeywordsAndRegexRespectXraySemantics()
    {
        var converted = ConvertRules("""
        [{"domain":"example","outboundTag":"remote"},
         {"domain":"regexp:^Check\\($","outboundTag":"remote"},
         {"domain":"regexp:^a[)]$","outboundTag":"remote"},
         {"domain":["full:valid.test","regexp:bad("],"outboundTag":"direct"},
         {"domain":"regexp:bad)","outboundTag":"direct"}]
        """);
        await Assert.That(converted.Lines).Contains("DOMAIN-KEYWORD,example,→ Xray");
        await Assert.That(converted.Lines).Contains("DOMAIN-REGEX,(?-i)^Check\\($,→ Xray");
        await Assert.That(converted.Lines).Contains("DOMAIN-REGEX,(?-i)^a[)]$,→ Xray");
        await Assert.That(converted.Lines.Any(rule => rule.Contains("valid.test"))).IsFalse();
        await Assert.That(converted.Report.Skipped).Count().IsEqualTo(2);
        await Assert.That(converted.Report.Skipped.All(reason => reason.Contains("unsafe domain regex"))).IsTrue();
    }

    [Test]
    public async Task DecisionChangingSkipsSuppressExplicitDirectCatchAllButInformationalSkipsDoNot()
    {
        var partial = ConvertRules("""
        [{"domain":"full:working.test","outboundTag":"remote"},
         {"outboundTag":"direct"},
         {"inboundTag":["unsupported"],"outboundTag":"remote"},
         {"network":"tcp,udp","outboundTag":"direct"}]
        """);
        // The non-final DIRECT catch-all is skipped, so the later explicit
        // catch-all must not survive either: incomplete conversion is fail-safe.
        await Assert.That(partial.CatchAllPolicy).IsNull();
        await Assert.That(partial.Report.Incomplete).IsTrue();
        await Assert.That(partial.Report.Skipped.Any(reason => reason.Contains("non-final unconditional"))).IsTrue();
        var partialYaml = MihomoConfigGenerator.Generate(new(Plan(), partial));
        await Assert.That(partialYaml).Contains("skipped=2, incomplete=true");
        await Assert.That(partialYaml).Contains("fail-safe fallback");
        await Assert.That(partialYaml.TrimEnd().EndsWith("'MATCH,→ Xray'")).IsTrue();
        await Assert.That(partialYaml).DoesNotContain("MATCH,DIRECT");

        var complete = ConvertRules("""[false,{"network":"tcp,udp","outboundTag":"direct"}]""");
        await Assert.That(complete.Report.Incomplete).IsFalse();
        await Assert.That(complete.Report.Skipped[0]).Contains("informational");
        await Assert.That(MihomoConfigGenerator.Generate(new(Plan(), complete)).TrimEnd().EndsWith("'MATCH,DIRECT'")).IsTrue();
    }

    [Test]
    public async Task DecisionAffectingSkipStopsLaterDirectRulesSoSkippedProxyCannotLeak()
    {
        var converted = ConvertRules("""
        [{"domain":"full:before.test","outboundTag":"remote"},
         {"source":["unsupported"],"outboundTag":"remote"},
         {"domain":"full:leak.test","outboundTag":"direct"},
         {"domain":"full:after.test","outboundTag":"direct"}]
        """);
        await Assert.That(converted.Report.Incomplete).IsTrue();
        await Assert.That(converted.CatchAllPolicy).IsNull();
        await Assert.That(converted.Report.Skipped.Any(reason => reason.Contains("unsupported rule field"))).IsTrue();

        var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted));
        // Rules before the first decision-affecting skip are still valid.
        await Assert.That(yaml).Contains("DOMAIN,before.test,→ Xray");
        // Rules after it are ignored; an earlier skipped PROXY rule cannot make
        // a later DIRECT rule win and send user traffic around Xray.
        await Assert.That(yaml).DoesNotContain("leak.test");
        await Assert.That(yaml).DoesNotContain("after.test");
        await Assert.That(yaml.TrimEnd().EndsWith("'MATCH,→ Xray'")).IsTrue();
    }

    [Test]
    public async Task MarkerMetadataAndConversionShareTheSamePosition()
    {
        foreach (var (markerRules, isRange, expectedWarning) in new[]
        {
            ("""{"ruleTag":"label_user_custom_rules_append","domain":"full:placeholder.test","outboundTag":"direct"}""", false, ""),
            ("""{"ruleTag":"USER_CUSTOM_RULES_START"},{"domain":"full:placeholder.test","outboundTag":"direct"},{"ruleTag":"USER_CUSTOM_RULES_END"}""", true, "legacy START/END"),
            ("""{"ruleTag":"USER_CUSTOM_RULES"},{"ruleTag":"USER_CUSTOM_RULES_DUPLICATE","domain":"full:placeholder.test","outboundTag":"direct"}""", false, "duplicate"),
            ("""{"ruleTag":"USER_CUSTOM_RULES_END","domain":"full:placeholder.test","outboundTag":"direct"}""", false, "orphan"),
            ("""{"ruleTag":"USER_CUSTOM_RULES_START"}""", false, "orphan")
        })
        {
            var item = XrayPayloadParser.Parse($$$"""
            {"outbounds":[{"tag":"remote","protocol":"vless"}],"routing":{"rules":[
              {"domain":"full:before.test","outboundTag":"remote"},
              {{{markerRules}}},
              {"domain":"full:after.test","outboundTag":"remote"}
            ]}}
            """)[0];
            await Assert.That(item.UserRulesMarker!.StartIndex).IsEqualTo(1);
            await Assert.That(item.UserRulesMarker!.IsRange).IsEqualTo(isRange);
            if (isRange) await Assert.That(item.UserRulesMarker.EndIndex).IsEqualTo(3);
            await Assert.That(item.Warnings.Any(warning => warning.Contains(expectedWarning))).IsEqualTo(expectedWarning.Length > 0);
            var converted = XrayRuleConverter.Convert(item.Source["routing"]!["rules"]!.AsArray(), "remote", MihomoConfigGenerator.ProxyName, marker: item.UserRulesMarker);
            await Assert.That(converted.Lines.SequenceEqual(new[] { "DOMAIN,before.test,→ Xray", "# __V2FL_USER_RULES__", "DOMAIN,after.test,→ Xray" })).IsTrue();
            if (isRange) await Assert.That(converted.Report.Skipped[0]).Contains("legacy user rules range");
            var yaml = MihomoConfigGenerator.Generate(new(Plan(), converted, [new("DOMAIN", "inserted.test", "DIRECT")]));
            var position = yaml.IndexOf("DOMAIN,inserted.test,DIRECT", StringComparison.Ordinal);
            await Assert.That(position > yaml.IndexOf("DOMAIN,before.test", StringComparison.Ordinal) && position < yaml.IndexOf("DOMAIN,after.test", StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    public async Task PayloadArrayReportsInvalidEntriesWithoutDiscardingValidConfigs()
    {
        var items = XrayPayloadParser.Parse("""
        [42,{"outbounds":[]},{"outbounds":[{"protocol":7}]},
         {"outbounds":[{"protocol":"vless","protocol":"socks"}]},{"outbounds":[{"protocol":"vless"}]}]
        """);
        await Assert.That(items).Count().IsEqualTo(1);
        await Assert.That(items[0].Warnings).Count().IsEqualTo(4);
        await Assert.That(items[0].Warnings[0]).Contains("not an object");
        await Assert.That(items[0].Warnings[1]).Contains("no main outbound");
        await Assert.That(items[0].Warnings[2]).Contains("no protocol");
        await Assert.That(items[0].Warnings[3]).Contains("invalid JSON object properties");
        await Assert.That(() => XrayPayloadParser.Parse("[]")).Throws<System.Text.Json.JsonException>();
        await Assert.That(() => XrayPayloadParser.Parse("[42,{}]")).Throws<System.Text.Json.JsonException>();
    }

    [Test]
    public async Task AdapterRejectsAmbiguousOrUnprotectedOutboundsAndSanitizesTopLevel()
    {
        foreach (var invalid in new[]
        {
            """[{"tag":"main","protocol":"vless"},{"tag":"aux","protocol":"freedom"},{"tag":"aux","protocol":"blackhole"}]""",
            """[{"protocol":"dns"}]""",
            """[{"protocol":"BLACKHOLE"}]""",
            """[{"protocol":"vless","proxySettings":{"tag":"elsewhere"}}]""",
            """[{"protocol":"vless","streamSettings":{"xhttpSettings":{"downloadSettings":{"address":"example.test"}}}}]""",
            """[{"protocol":"vless","streamSettings":{"splitHttpSettings":{"extra":{"downloadSettings":{}}}}}]""",
            """[{"protocol":"vless","streamSettings":false}]""",
            """[{"protocol":"vless","streamSettings":{"sockopt":{},"Sockopt":{"dialerProxy":"unsafe"}}}]""",
            """[{"protocol":"vless","Protocol":"freedom"}]"""
        })
        {
            var invalidSource = new JsonObject { ["outbounds"] = JsonNode.Parse(invalid) };
            await Assert.That(() => XrayConfigAdapter.Adapt(invalidSource, Options("hash"))).Throws<InvalidOperationException>();
        }
        var source = JsonNode.Parse("""
        {"outbounds":[{"protocol":"vless"}],"log":{"access":"example.log","dnsLog":true},
         "env":{},"Api":{},"metrics":{},"stats":{},"reverse":{},"Log":{"error":"example.log"},"dns":{"tag":"dns"},"observatory":{}}
        """)!.AsObject();
        var adapted = XrayConfigAdapter.Adapt(source, Options("hash"));
        await Assert.That(adapted.Config["log"]!.ToJsonString()).IsEqualTo("""{"loglevel":"warning"}""");
        foreach (var key in new[] { "env", "Api", "Log", "metrics", "stats", "reverse" })
            await Assert.That(adapted.Config.ContainsKey(key)).IsFalse();
        await Assert.That(adapted.Config["dns"]!.ToJsonString()).IsEqualTo(source["dns"]!.ToJsonString());
        await Assert.That(adapted.Config.ContainsKey("observatory")).IsTrue();
        await Assert.That(adapted.Warnings).Count().IsEqualTo(6);
    }

    [Test]
    public async Task OutboundProtocolTakesPrecedenceOverTagName()
    {
        var item = XrayPayloadParser.Parse("""
        {"outbounds":[{"tag":"remote","protocol":"vless"},{"tag":"direct","protocol":"socks"},
        {"tag":"bypass","protocol":"Freedom"},{"tag":"discard","protocol":"blackhole"}],"routing":{"rules":[
        {"domain":"full:remote.test","outboundTag":"remote"},
        {"domain":"full:bypass.test","outboundTag":"bypass"},{"domain":"full:discard.test","outboundTag":"discard"},
        {"domain":"full:legacy-direct.test","outboundTag":"direct"}]}}
        """)[0];
        var adapted = XrayConfigAdapter.Adapt(item.Source, Options("hash"));
        await Assert.That(adapted.OutboundProtocols["direct"]).IsEqualTo("socks");
        var converted = XrayRuleConverter.Convert(item.Source["routing"]!["rules"]!.AsArray(), item.MainOutboundTag, MihomoConfigGenerator.ProxyName, adapted.OutboundProtocols);
        await Assert.That(converted.Lines.SequenceEqual(new[] { "DOMAIN,remote.test,→ Xray", "DOMAIN,bypass.test,DIRECT", "DOMAIN,discard.test,REJECT" })).IsTrue();
        await Assert.That(converted.Report.Skipped[0]).Contains("unsupported protocol");
        await Assert.That(converted.Report.Incomplete).IsTrue();
    }

    [Test]
    public async Task ControllerSecretAndDnsSettingsAreValidYamlAndResolverConflictsAreReported()
    {
        const string secret = "an'example:secret";
        var converted = ConvertRules("""[{"ip":"1.1.1.100/24","outboundTag":"block"}]""");
        var input = new MihomoGenerationInput(Plan(), converted, Tun: new(IPv6: true), ControllerSecret: secret);
        await Assert.That(input.ToString()).DoesNotContain(secret);
        var yaml = MihomoConfigGenerator.Generate(input);
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var dns = (YamlMappingNode)root.Children[new YamlScalarNode("dns")];
        await Assert.That(((YamlScalarNode)root.Children[new YamlScalarNode("secret")]).Value).IsEqualTo(secret);
        await Assert.That(((YamlScalarNode)root.Children[new YamlScalarNode("ipv6")]).Value).IsEqualTo("true");
        await Assert.That(((YamlScalarNode)dns.Children[new YamlScalarNode("ipv6")]).Value).IsEqualTo("true");
        await Assert.That(yaml).Contains("secret: 'an''example:secret'");
        await Assert.That(yaml).DoesNotContain("# warning: subscription IP rule overlaps DNS resolver");
        await Assert.That(yaml).DoesNotContain("(DST-PORT,53)),DIRECT");
        await Assert.That(yaml).DoesNotContain("(DST-PORT,853)),DIRECT");
        await Assert.That(yaml).DoesNotContain("IP-CIDR,1.1.1.1/32,DIRECT");
    }

    [Test]
    public async Task GeneratorRejectsRulesWithControlsOrPrematureMatch()
    {
        foreach (var line in new[] { "DOMAIN,example\n.test,DIRECT", "# comment\u2028next line", "MATCH,DIRECT" })
            await Assert.That(() => MihomoConfigGenerator.Generate(new(Plan(), new ConvertedRules([line], new ConversionReport())))).Throws<ArgumentException>();
        await Assert.That(() => MihomoConfigGenerator.Generate(new(Plan(), ConvertRules("[]"), [new("DOMAIN", "test", "DIRECT", ["no-resolve\t"])]))).Throws<ArgumentException>();
    }

    private static AdapterOptions Options(string hash) => new(2080, "bridge-user", "bridge-pass", 2081, Enumerable.Range(1, 16).Select(x => (byte)x).ToArray(), hash);
}
