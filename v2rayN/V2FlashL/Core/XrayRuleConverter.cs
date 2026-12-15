using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServiceLib.V2FlashL;

namespace V2FlashL.Core;

public static class XrayRuleConverter
{
    internal const string UserRulesInsertion = "# __V2FL_USER_RULES__";
    private const string NoResolve = ",no-resolve";

    public static ConvertedRules Convert(JsonArray routingRules, string sourceMainTag, string targetProxyName)
        => Convert(routingRules, sourceMainTag, targetProxyName, null);

    public static ConvertedRules Convert(JsonArray routingRules, string sourceMainTag, string targetProxyName,
        IReadOnlyDictionary<string, string>? outboundProtocols = null, UserRulesMarker? marker = null,
        string bridgeInboundTag = V2FlashLConstants.BridgeInboundTag,
        IReadOnlyCollection<string>? sourceInboundTags = null, string? domainStrategy = null,
        bool routingScriptPresent = false)
    {
        var lines = new List<string>();
        var report = new ConversionReport();
        // Xray routing.domainStrategy:
        //  - AsIs/absent: IP rules never resolve a domain target -> no-resolve.
        //  - IPOnDemand: resolve when an IP condition is first evaluated -> inline resolve.
        //  - IPIfNonMatch: pass 1 ignores IP conditions for domains; only if no
        //    rule matches does Xray resolve and re-run all rules (pass 2). Mihomo
        //    is single-pass, so pass 1 is emitted with no-resolve and resolving
        //    copies of IP-containing rules are appended after all pass-1 rules.
        //    An explicit catch-all (network tcp,udp) matches in pass 1, making
        //    pass 2 unreachable, so no copies are emitted in that case.
        var strategy = domainStrategy?.Trim().ToLowerInvariant();
        var ipIfNonMatch = strategy == "ipifnonmatch";
        var resolveIpForRules = strategy == "ipondemand";
        var pass2Candidates = new List<(JsonObject Rule, string Policy, string? Tag)>();
        var sourceInbounds = sourceInboundTags is null
            ? null
            : new HashSet<string>(sourceInboundTags, StringComparer.Ordinal);
        var detectedMarker = XrayPayloadParser.DetectMarker(routingRules, report.Warnings);
        marker ??= detectedMarker;
        if (marker is not null && (marker.StartIndex < 0 || marker.EndIndex < marker.StartIndex || marker.EndIndex >= routingRules.Count))
            throw new ArgumentOutOfRangeException(nameof(marker), "User rules marker is outside the routing array.");

        var lastRule = routingRules.Count - 1;
        while (lastRule >= 0 && (routingRules[lastRule] is not JsonObject tailRule || IsMarker(tailRule))) lastRule--;

        string? catchAllPolicy = null;
        // A decision-affecting skip means a later subscription rule can no
        // longer be trusted: the skipped rule could have matched first and
        // changed the policy (for example PROXY skipped, then DIRECT matched).
        // Keep rules before the first such skip, ignore the rest, and let the
        // generator finish with MATCH,→ Xray (fail-closed).
        var decisionBroken = false;
        if (routingScriptPresent)
        {
            // Xray routing.script (Lua) can override rule decisions; it is not
            // converted, so treat conversion as incomplete/fail-safe instead of
            // silently trusting the converted rules.
            report.Incomplete = true;
            report.Skipped.Add("routing.script: routing scripts are not converted; routing decision may be affected (incomplete conversion).");
            decisionBroken = true;
        }
        void SkipRule(int ruleIndex, string reason, bool affectsDecision)
        {
            Skip(report, ruleIndex, reason, affectsDecision);
            if (affectsDecision) decisionBroken = true;
        }
        for (var index = 0; index < routingRules.Count; index++)
        {
            if (index == marker?.StartIndex)
            {
                lines.Add(UserRulesInsertion);
                report.Converted.Add($"Rule {index}: user marker preserved as insertion position.");
            }
            if (routingRules[index] is not JsonObject rule)
            {
                SkipRule(index, "not an object", false);
                continue;
            }
            if (IsMarker(rule)) continue;

            var affectsDecision = index < lastRule || rule.Any(p => p.Key is not ("ruleTag" or "type" or "outboundTag"));
            if (marker is not null && index >= marker.StartIndex && index <= marker.EndIndex)
            {
                // Replacing a user-rules marker is planned work: rules after the
                // marker keep their order relative to user rules and must not be
                // dropped as if an unknown rule had been skipped. It is not an
                // incomplete conversion either, so Incomplete=false preserves an
                // explicit catch-all policy from the remaining rules.
                Skip(report, index, marker.IsRange ? "replaced by the legacy user rules range" : "replaced by the user rules marker", false);
                continue;
            }
            // XrayConfigAdapter replaces every original inbound with the single
            // v2fl-bridge SOCKS inbound. Conditions are ANDed, so an inboundTag
            // naming only tags that exist in neither the source config nor the
            // bridge can never match. Treating such a dead rule (e.g. DNS-DOH
            // inboundTag=dnsapp) as decision-affecting used to stop conversion at
            // the first rule and drop every later subscription rule, including
            // torrent DIRECT rules.
            if (!TryReadInboundTags(rule, out var inboundTags, out var inboundReason))
            {
                SkipRule(index, inboundReason, affectsDecision);
                continue;
            }
            var hasInboundTag = inboundTags.Count > 0;
            if (hasInboundTag && !inboundTags.Contains(bridgeInboundTag))
            {
                var tagList = string.Join(",", inboundTags.OrderBy(x => x, StringComparer.Ordinal));
                // An original inbound tag may describe traffic that now enters the
                // single bridge (e.g. the original TUN inbound). We cannot express
                // that distinction in Mihomo, so such a rule must stay fail-safe.
                // Only tags that match neither the bridge nor any source inbound
                // are provably dead and safe to skip as informational.
                var refersToSourceInbound = sourceInbounds is null || inboundTags.Any(sourceInbounds.Contains);
                if (refersToSourceInbound)
                {
                    SkipRule(index,
                        $"inboundTag [{tagList}] refers to an original inbound whose traffic may now enter via the single bridge; cannot be converted safely",
                        affectsDecision);
                    continue;
                }
                Skip(report, index,
                    $"inboundTag [{tagList}] matches no source inbound or adapted bridge inbound; rule cannot match",
                    false);
                continue;
            }
            // Conditions are ANDed. Never salvage a rule by dropping one of its predicates.
            // inboundTag is allowed here only because it was proven above to match
            // the single bridge inbound (the condition is always true for adapted traffic).
            var unsupportedFields = rule.Select(pair => pair.Key)
                .Where(key => key is not ("ruleTag" or "type" or "outboundTag" or "domain" or "ip" or "port" or "network" or "process" or "inboundTag"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var badRuleType = rule.ContainsKey("type") && JsonSupport.StrictString(rule["type"]) != "field";
            if (unsupportedFields.Count > 0 || badRuleType)
            {
                SkipRule(index, unsupportedFields.Count > 0
                    ? $"unsupported rule field [{string.Join(",", unsupportedFields)}]; entire rule skipped"
                    : "unsupported rule type (expected field); entire rule skipped",
                    affectsDecision);
                continue;
            }
            if (!TryBuildConditionGroups(rule, resolveIpForRules, out var groups, out var reason))
            {
                SkipRule(index, reason, affectsDecision);
                continue;
            }
            var outbound = JsonSupport.StrictString(rule["outboundTag"]);
            var policy = MapPolicy(outbound, sourceMainTag, targetProxyName, outboundProtocols);
            if (policy is null)
            {
                SkipRule(index, outboundProtocols is null ? "unsupported outbound tag" : "outbound tag has a missing or unsupported protocol", affectsDecision);
                continue;
            }
            if (groups.Count == 0)
            {
                if (index != lastRule)
                {
                    SkipRule(index, "non-final unconditional rule", true);
                }
                else if (decisionBroken)
                {
                    // The skipped earlier rule may have redirected this catch-all;
                    // do not keep an explicit DIRECT catch-all in that case.
                    report.Converted.Add($"Rule {index}: final catch-all ignored after an earlier decision-affecting skip.");
                }
                else
                {
                    catchAllPolicy = policy;
                    report.Converted.Add($"Rule {index}: explicit final catch-all.");
                }
                continue;
            }
            if (groups.Count > 1 && groups.SelectMany(group => group).Any(expression => !BalancedParentheses(expression, regex: false)))
            {
                SkipRule(index, "matcher parentheses are unsafe inside a Mihomo logical rule", affectsDecision);
                continue;
            }

            if (decisionBroken)
            {
                report.Converted.Add($"Rule {index}: ignored after incomplete conversion (fail-safe → Xray).");
                continue;
            }

            var tag = SafeComment(JsonSupport.StrictString(rule["ruleTag"]));
            AppendConvertedRule(lines, tag, groups, policy);
            if (ipIfNonMatch && rule.ContainsKey("ip"))
            {
                pass2Candidates.Add((rule, policy, tag));
            }
            report.Converted.Add($"Rule {index}: {tag ?? "untagged"}.");
        }

        if (ipIfNonMatch && pass2Candidates.Count > 0)
        {
            if (catchAllPolicy is not null)
            {
                report.Warnings.Add("routing.domainStrategy=IPIfNonMatch: explicit catch-all matches in pass 1, so IP rules for domains are not resolved (no second pass).");
            }
            else if (!decisionBroken)
            {
                var appended = 0;
                foreach (var (candidateRule, candidatePolicy, candidateTag) in pass2Candidates)
                {
                    if (!TryBuildConditionGroups(candidateRule, resolveIpForRules: true, out var secondGroups, out _))
                        continue;
                    if (secondGroups.Count > 1 && secondGroups.SelectMany(group => group).Any(expression => !BalancedParentheses(expression, regex: false)))
                        continue;
                    AppendConvertedRule(lines, candidateTag is null ? null : $"{candidateTag} [IPIfNonMatch pass 2]", secondGroups, candidatePolicy);
                    appended++;
                }
                if (appended > 0)
                    report.Warnings.Add($"routing.domainStrategy=IPIfNonMatch: {appended} IP-containing rule(s) duplicated for the second pass.");
            }
        }
        return new(lines, report, catchAllPolicy);
    }

    private static void AppendConvertedRule(List<string> lines, string? tag, List<List<string>> groups, string policy)
    {
        if (tag is not null) lines.Add($"#region {tag}");
        if (groups.Count == 1)
        {
            lines.AddRange(groups[0].Select(expression =>
            {
                // Only IP/GEOIP expressions can carry the no-resolve flag;
                // a regex body may legitimately end with the literal text
                // ",no-resolve" and must not be rewritten as a flag.
                var isIpExpression = expression.StartsWith("IP-CIDR,", StringComparison.Ordinal)
                    || expression.StartsWith("IP-CIDR6,", StringComparison.Ordinal)
                    || expression.StartsWith("GEOIP,", StringComparison.Ordinal);
                return isIpExpression && expression.EndsWith(NoResolve, StringComparison.Ordinal)
                    ? $"{expression[..^NoResolve.Length]},{policy}{NoResolve}"
                    : $"{expression},{policy}";
            }));
        }
        else
        {
            lines.Add($"AND,(({string.Join("),(", groups.Select(ToGroupExpression))})),{policy}");
        }
        if (tag is not null) lines.Add($"#endregion {tag}");
    }

    private static bool TryReadInboundTags(JsonObject rule, out HashSet<string> inboundTags, out string reason)
    {
        inboundTags = new HashSet<string>(StringComparer.Ordinal);
        reason = string.Empty;
        if (!rule.TryGetPropertyValue("inboundTag", out var node))
        {
            return true;
        }
        IEnumerable<JsonNode?> values = node is JsonArray array ? array : new JsonNode?[] { node };
        foreach (var value in values)
        {
            if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var tag) ||
                string.IsNullOrWhiteSpace(tag) || HasUnsafeLineCharacters(tag))
            {
                reason = "invalid or empty inboundTag matcher";
                return false;
            }
            inboundTags.Add(tag);
        }
        if (inboundTags.Count == 0)
        {
            reason = "invalid or empty inboundTag matcher";
            return false;
        }
        return true;
    }

    private static void Skip(ConversionReport report, int index, string reason, bool affectsDecision)
    {
        report.Incomplete |= affectsDecision;
        report.Skipped.Add($"Rule {index}: {reason}; {(affectsDecision ? "routing decision may be affected (incomplete conversion)" : "informational skip only")}.");
    }

    private static bool IsMarker(JsonObject rule) => XrayPayloadParser.ContainsMarker(JsonSupport.StrictString(rule["ruleTag"]));

    private static bool TryBuildConditionGroups(JsonObject rule, bool resolveIpForRules, out List<List<string>> groups, out string reason)
    {
        groups = [];
        reason = string.Empty;
        foreach (var key in new[] { "domain", "ip", "port", "network", "process" })
        {
            if (!rule.TryGetPropertyValue(key, out var node)) continue;
            IEnumerable<JsonNode?> values = node is JsonArray array ? array : new JsonNode?[] { node };
            if (!values.Any() || values.Any(value => value is not JsonValue scalar ||
                    (scalar.GetValueKind() != JsonValueKind.String && !(key == "port" && scalar.GetValueKind() == JsonValueKind.Number)) ||
                    string.IsNullOrWhiteSpace(value.ToString()) || HasUnsafeLineCharacters(value.ToString())))
            {
                reason = $"invalid or empty {key} matcher";
                return false;
            }

            var group = new List<string>();
            var strings = JsonSupport.Strings(node);
            if (key is "port" or "network") strings = strings.SelectMany(text => text.Split(',', StringSplitOptions.TrimEntries));
            foreach (var value in strings)
            {
                var expression = key switch
                {
                    "domain" when IsSingleArgument(value) || IsRegexValue("domain", value) => ConvertDomain(value),
                    "ip" when IsSingleArgument(value) => ConvertIp(value, noResolve: !resolveIpForRules),
                    "process" when IsSingleArgument(value) || IsRegexValue("process", value) => ConvertProcess(value),
                    "port" when ValidPort(value) => $"DST-PORT,{value}",
                    "network" when value.ToLowerInvariant() is "tcp" or "udp" => $"NETWORK,{value.ToUpperInvariant()}",
                    _ => null
                };
                if (expression is null)
                {
                    reason = key switch
                    {
                        "ip" => "malformed IP/CIDR or unsupported GEOIP matcher",
                        "domain" or "process" when value.Contains("regexp:", StringComparison.OrdinalIgnoreCase) => $"invalid or unsafe {key} regex",
                        _ => $"unsupported or ambiguous {key} matcher"
                    };
                    return false;
                }
                if (!group.Contains(expression)) group.Add(expression);
            }
            if (key == "port" && group is ["DST-PORT,0-65535"]) continue;
            if (key == "network" && group.Count == 2) continue;
            groups.Add(group);
        }
        return true;
    }

    private static string ToGroupExpression(List<string> group) => group.Count == 1 ? group[0] : $"OR,(({string.Join("),(", group)}))";

    private static bool IsSingleArgument(string value) => !value.Contains(',') && !value.StartsWith("ext:", StringComparison.OrdinalIgnoreCase);

    // Regex bodies may legitimately contain commas (e.g. ^a{1,2}$); JSON keeps
    // the value as one string, so only non-regex matchers use comma ambiguity.
    private static bool IsRegexValue(string key, string value) => key switch
    {
        "domain" => value.StartsWith("regexp:", StringComparison.OrdinalIgnoreCase),
        "process" => value.StartsWith("regexp:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("path-regexp:", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string? ConvertDomain(string value)
    {
        var colon = value.IndexOf(':');
        if (colon < 0) return $"DOMAIN-KEYWORD,{value}";
        var body = value[(colon + 1)..];
        if (string.IsNullOrWhiteSpace(body)) return null;
        return value[..colon].ToLowerInvariant() switch
        {
            "geosite" => $"GEOSITE,{body}",
            "domain" => $"DOMAIN-SUFFIX,{body}",
            "full" => $"DOMAIN,{body}",
            // Mihomo forces ignore-case for DOMAIN-REGEX; Xray only does so if the expression asks for it.
            "regexp" when !RuleValueUtil.HasRegexWhitespaceHazard(body) && BalancedParentheses(body, regex: true) => $"DOMAIN-REGEX,(?-i){body}",
            "keyword" => $"DOMAIN-KEYWORD,{body}",
            _ => null
        };
    }

    private static string? ConvertIp(string value, bool noResolve)
    {
        var suffix = noResolve ? NoResolve : string.Empty;
        if (value.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase))
        {
            var code = value[6..];
            return string.IsNullOrWhiteSpace(code) || code.StartsWith('!') ? null : $"GEOIP,{code}{suffix}";
        }
        var pair = value.Split('/', 2);
        var addressText = pair[0];
        if (addressText.Contains('%') || !IPAddress.TryParse(addressText, out var address)) return null;
        var isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        // IPAddress also accepts shorthand/octal/hex IPv4 forms that netip.ParsePrefix does not.
        if (!isV6 && !string.Equals(addressText, address.ToString(), StringComparison.Ordinal)) return null;
        var maxPrefix = isV6 ? 128 : 32;
        var prefix = maxPrefix;
        if (pair.Length == 2 && (!pair[1].All(char.IsAsciiDigit) ||
            !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix > maxPrefix)) return null;
        if (prefix < maxPrefix)
        {
            var bytes = address.GetAddressBytes();
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(bytes[i] & (0xFF << (8 - Math.Clamp(prefix - (i * 8), 0, 8))));
            address = new IPAddress(bytes);
        }
        return $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{address}/{prefix.ToString(CultureInfo.InvariantCulture)}{suffix}";
    }

    private static string? ConvertProcess(string value)
    {
        var colon = value.IndexOf(':');
        if (colon < 0 || RuleValueUtil.IsWindowsDrivePath(value))
            return value.Contains('/') || value.Contains('\\') ? $"PROCESS-PATH,{value}" : $"PROCESS-NAME,{value}";

        var body = value[(colon + 1)..];
        if (string.IsNullOrWhiteSpace(body)) return null;
        return value[..colon].ToLowerInvariant() switch
        {
            "name" or "legacy" => $"PROCESS-NAME,{body}",
            "path" => $"PROCESS-PATH,{body}",
            "regexp" => ConvertProcessRegex("PROCESS-NAME-REGEX", body),
            "path-regexp" => ConvertProcessRegex("PROCESS-PATH-REGEX", body),
            "wildcard" => $"PROCESS-NAME-WILDCARD,{body}",
            "path-wildcard" => $"PROCESS-PATH-WILDCARD,{body}",
            _ => null
        };
    }

    private static string? ConvertProcessRegex(string type, string body)
    {
        // A path-like expression must use the PATH matcher; Mihomo's NAME matcher
        // compares the executable name only and would never match a full path.
        if (type == "PROCESS-NAME-REGEX" &&
            (RuleValueUtil.IsWindowsDrivePath(body) || body.StartsWith('/') || body.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            type = "PROCESS-PATH-REGEX";
        }
        // Mihomo compiles PROCESS-*-REGEX with regexp2.IgnoreCase; Xray regexes
        // are case-sensitive unless the expression enables (?i) itself. Prefix
        // (?-i) so ^CURL$ does not start matching curl; an inline (?i) still wins.
        return !RuleValueUtil.HasRegexWhitespaceHazard(body)
            && RuleValueUtil.TryNormalizeRegex(body, escapeWindowsPath: true, out var pattern)
            ? $"{type},(?-i){pattern}"
            : null;
    }

    private static bool BalancedParentheses(string value, bool regex)
    {
        var depth = 0;
        var inClass = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (regex)
            {
                if (c == '\\')
                {
                    if (++i == value.Length) return false;
                    continue;
                }
                if (inClass)
                {
                    if (c == ']') inClass = false;
                    continue;
                }
                if (c == '[')
                {
                    inClass = true;
                    continue;
                }
            }
            if (c == '(') depth++;
            if (c == ')' && --depth < 0) return false;
        }
        return depth == 0 && !inClass;
    }

    private static bool ValidPort(string token)
    {
        var pair = token.Split('-');
        return pair.Length is 1 or 2 && pair.All(p => p.Length > 0 && p.All(char.IsAsciiDigit) && ushort.TryParse(p, out _)) &&
            (pair.Length == 1 || ushort.Parse(pair[0]) <= ushort.Parse(pair[1]));
    }

    internal static bool HasUnsafeLineCharacters(string text) => text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    internal static string? SafeComment(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.') ? text.Trim() : null;

    private static string? MapPolicy(string? outbound, string sourceMainTag, string targetProxyName, IReadOnlyDictionary<string, string>? protocols)
    {
        if (outbound is null) return null;
        if (outbound == sourceMainTag) return targetProxyName;
        if (protocols is not null)
            return protocols.TryGetValue(outbound, out var protocol) ? protocol.ToLowerInvariant() switch
            {
                "freedom" => "DIRECT",
                "blackhole" => "REJECT",
                _ => null
            } : null;
        return outbound switch
        {
            "direct" => "DIRECT",
            "block" or "reject" => "REJECT",
            _ => null
        };
    }
}
