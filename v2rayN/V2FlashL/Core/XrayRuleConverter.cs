using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V2FlashL.Core;

public static class XrayRuleConverter
{
    internal const string UserRulesInsertion = "# __V2FL_USER_RULES__";
    private const string NoResolve = ",no-resolve";

    public static ConvertedRules Convert(JsonArray routingRules, string sourceMainTag, string targetProxyName)
        => Convert(routingRules, sourceMainTag, targetProxyName, null);

    public static ConvertedRules Convert(JsonArray routingRules, string sourceMainTag, string targetProxyName,
        IReadOnlyDictionary<string, string>? outboundProtocols = null, UserRulesMarker? marker = null)
    {
        var lines = new List<string>();
        var report = new ConversionReport();
        var detectedMarker = XrayPayloadParser.DetectMarker(routingRules, report.Warnings);
        marker ??= detectedMarker;
        if (marker is not null && (marker.StartIndex < 0 || marker.EndIndex < marker.StartIndex || marker.EndIndex >= routingRules.Count))
            throw new ArgumentOutOfRangeException(nameof(marker), "User rules marker is outside the routing array.");

        var lastRule = routingRules.Count - 1;
        while (lastRule >= 0 && (routingRules[lastRule] is not JsonObject tailRule || IsMarker(tailRule))) lastRule--;

        string? catchAllPolicy = null;
        for (var index = 0; index < routingRules.Count; index++)
        {
            if (index == marker?.StartIndex)
            {
                lines.Add(UserRulesInsertion);
                report.Converted.Add($"Rule {index}: user marker preserved as insertion position.");
            }
            if (routingRules[index] is not JsonObject rule)
            {
                Skip(report, index, "not an object", false);
                continue;
            }
            if (IsMarker(rule)) continue;

            var affectsDecision = index < lastRule || rule.Any(p => p.Key is not ("ruleTag" or "type" or "outboundTag"));
            if (marker is not null && index >= marker.StartIndex && index <= marker.EndIndex)
            {
                Skip(report, index, marker.IsRange ? "replaced by the legacy user rules range" : "replaced by the user rules marker", affectsDecision);
                continue;
            }
            // Conditions are ANDed. Never salvage a rule by dropping one of its predicates.
            if (rule.Any(p => p.Key is not ("ruleTag" or "type" or "outboundTag" or "domain" or "ip" or "port" or "network" or "process")) ||
                (rule.ContainsKey("type") && JsonSupport.StrictString(rule["type"]) != "field"))
            {
                Skip(report, index, "unsupported rule field or type; entire rule skipped", affectsDecision);
                continue;
            }
            if (!TryBuildConditionGroups(rule, out var groups, out var reason))
            {
                Skip(report, index, reason, affectsDecision);
                continue;
            }
            var outbound = JsonSupport.StrictString(rule["outboundTag"]);
            var policy = MapPolicy(outbound, sourceMainTag, targetProxyName, outboundProtocols);
            if (policy is null)
            {
                Skip(report, index, outboundProtocols is null ? "unsupported outbound tag" : "outbound tag has a missing or unsupported protocol", affectsDecision);
                continue;
            }
            if (groups.Count == 0)
            {
                if (index != lastRule) Skip(report, index, "non-final unconditional rule", true);
                else
                {
                    catchAllPolicy = policy;
                    report.Converted.Add($"Rule {index}: explicit final catch-all.");
                }
                continue;
            }
            if (groups.Count > 1 && groups.SelectMany(group => group).Any(expression => !BalancedParentheses(expression, regex: false)))
            {
                Skip(report, index, "matcher parentheses are unsafe inside a Mihomo logical rule", affectsDecision);
                continue;
            }

            var tag = SafeComment(JsonSupport.StrictString(rule["ruleTag"]));
            if (tag is not null) lines.Add($"#region {tag}");
            if (groups.Count == 1)
                lines.AddRange(groups[0].Select(expression => expression.EndsWith(NoResolve, StringComparison.Ordinal)
                    ? $"{expression[..^NoResolve.Length]},{policy}{NoResolve}"
                    : $"{expression},{policy}"));
            else
                lines.Add($"AND,(({string.Join("),(", groups.Select(ToGroupExpression))})),{policy}");
            if (tag is not null) lines.Add($"#endregion {tag}");
            report.Converted.Add($"Rule {index}: {tag ?? "untagged"}.");
        }
        return new(lines, report, catchAllPolicy);
    }

    private static void Skip(ConversionReport report, int index, string reason, bool affectsDecision)
    {
        report.Incomplete |= affectsDecision;
        report.Skipped.Add($"Rule {index}: {reason}; {(affectsDecision ? "routing decision may be affected (incomplete conversion)" : "informational skip only")}.");
    }

    private static bool IsMarker(JsonObject rule) => XrayPayloadParser.ContainsMarker(JsonSupport.StrictString(rule["ruleTag"]));

    private static bool TryBuildConditionGroups(JsonObject rule, out List<List<string>> groups, out string reason)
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
                    "domain" when IsSingleArgument(value) => ConvertDomain(value),
                    "ip" when IsSingleArgument(value) => ConvertIp(value),
                    "process" when IsSingleArgument(value) => ConvertProcess(value),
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
            "regexp" when BalancedParentheses(body, regex: true) => $"DOMAIN-REGEX,(?-i){body}",
            "keyword" => $"DOMAIN-KEYWORD,{body}",
            _ => null
        };
    }

    private static string? ConvertIp(string value)
    {
        if (value.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase))
        {
            var code = value[6..];
            return string.IsNullOrWhiteSpace(code) || code.StartsWith('!') ? null : $"GEOIP,{code}{NoResolve}";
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
        return $"{(isV6 ? "IP-CIDR6" : "IP-CIDR")},{address}/{prefix.ToString(CultureInfo.InvariantCulture)}{NoResolve}";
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
        return RuleValueUtil.TryNormalizeRegex(body, escapeWindowsPath: true, out var pattern) ? $"{type},{pattern}" : null;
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
