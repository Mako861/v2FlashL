using System.Text.RegularExpressions;

namespace V2FlashL.Core;

/// <summary>
/// Parses the simple raw rule format edited in the v2FlashL settings:
/// DOMAIN-SUFFIX,example.com,DIRECT
/// IP-CIDR,1.2.3.4/32,DIRECT,no-resolve
/// PROCESS-NAME,app.exe,PROXY
/// </summary>
public static class UserRuleTextParser
{
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DOMAIN", "DOMAIN-SUFFIX", "DOMAIN-KEYWORD", "DOMAIN-REGEX",
        "IP-CIDR", "IP-CIDR6", "SRC-IP-CIDR",
        "PROCESS-NAME", "PROCESS-NAME-REGEX", "PROCESS-NAME-WILDCARD",
        "PROCESS-PATH", "PROCESS-PATH-REGEX", "PROCESS-PATH-WILDCARD",
        "GEOIP", "GEOSITE", "DST-PORT", "NETWORK"
    };

    /// <summary>Policies accepted in the editor; normalized to Mihomo targets.</summary>
    public static readonly IReadOnlyList<string> SupportedPolicies = ["DIRECT", "REJECT", "PROXY", "XRAY", "→ Xray"];

    public static IReadOnlyList<UserRule> Parse(string? text, string proxyName)
    {
        var result = new List<UserRule>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith('#') || raw.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var firstComma = raw.IndexOf(',');
            if (firstComma < 0)
            {
                continue;
            }
            var type = raw[..firstComma].Trim().ToUpperInvariant();
            if (!SupportedTypes.Contains(type))
            {
                continue;
            }

            string value;
            string policyText;
            List<string> rawFlags;
            if (RuleValueUtil.IsRegexType(type))
            {
                // Regex payloads may contain commas and are parsed from the last
                // comma, matching Mihomo's regex rule grammar.
                var lastComma = raw.LastIndexOf(',');
                if (lastComma <= firstComma)
                {
                    continue;
                }
                value = raw[(firstComma + 1)..lastComma].Trim();
                policyText = raw[(lastComma + 1)..].Trim();
                rawFlags = [];
            }
            else
            {
                var parts = raw.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length < 3)
                {
                    continue;
                }
                value = parts[1];
                policyText = parts[2];
                rawFlags = parts.Skip(3).ToList();
            }

            if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            {
                continue;
            }

            if (RuleValueUtil.IsRegexType(type) &&
                (RuleValueUtil.HasRegexWhitespaceHazard(value) ||
                 !RuleValueUtil.TryNormalizeRegex(value, escapeWindowsPath: type != "DOMAIN-REGEX", out value)))
            {
                continue;
            }

            var policy = policyText.ToUpperInvariant() switch
            {
                "DIRECT" => "DIRECT",
                "REJECT" or "BLOCK" => "REJECT",
                "PROXY" or "XRAY" or "→ XRAY" => proxyName,
                _ => null
            };
            if (policy is null)
            {
                continue;
            }

            // Runtime generation is backward compatible with previously saved
            // files: flags are dropped, never the rule itself (otherwise an old
            // REJECT rule could silently disappear). The editor validates flags
            // and refuses to save unsupported ones; no-resolve is kept only for
            // IP/GEOIP matchers where Mihomo actually supports it.
            var flags = rawFlags
                .Where(x => x.Length > 0)
                .Select(x => x.ToLowerInvariant())
                .Where(x => x == "no-resolve" && RuleValueUtil.SupportsNoResolve(type))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            result.Add(new UserRule(type, value, policy, flags));
        }

        return result;
    }
}

internal static class RuleValueUtil
{
    public static bool IsRegexType(string type) => type is "DOMAIN-REGEX" or "PROCESS-NAME-REGEX" or "PROCESS-PATH-REGEX";

    /// <summary>
    /// Mihomo's rule parser trims every comma-separated field, so a regex body
    /// with leading/trailing spaces or spaces around commas cannot be preserved
    /// exactly. Such patterns are rejected instead of silently changed.
    /// </summary>
    public static bool HasRegexWhitespaceHazard(string body)
    {
        if (body.Length == 0) return false;
        if (char.IsWhiteSpace(body[0]) || char.IsWhiteSpace(body[^1])) return true;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] != ',') continue;
            if ((i > 0 && char.IsWhiteSpace(body[i - 1])) || (i + 1 < body.Length && char.IsWhiteSpace(body[i + 1])))
                return true;
        }
        return false;
    }

    /// <summary>no-resolve is a valid parameter only for IP/GEOIP matchers in Mihomo.</summary>
    public static bool SupportsNoResolve(string? type)
        => type?.Trim().ToUpperInvariant() is "IP-CIDR" or "IP-CIDR6" or "SRC-IP-CIDR" or "GEOIP";

    public static bool IsWindowsDrivePath(string value)
        => value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';

    public static bool TryNormalizeRegex(string value, bool escapeWindowsPath, out string pattern)
    {
        // Treat values beginning with a Windows drive root as literal process paths.
        // Explicit regexes can use an anchor before the drive letter.
        pattern = escapeWindowsPath && IsWindowsDrivePath(value) ? Regex.Escape(value) : value;
        try
        {
            _ = new Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
