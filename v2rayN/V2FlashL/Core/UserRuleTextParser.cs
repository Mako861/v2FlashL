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

            var parts = raw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            var type = parts[0].ToUpperInvariant();
            var value = parts[1];
            if (!SupportedTypes.Contains(type) || string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            {
                continue;
            }

            if (RuleValueUtil.IsRegexType(type) &&
                !RuleValueUtil.TryNormalizeRegex(value, escapeWindowsPath: type != "DOMAIN-REGEX", out value))
            {
                continue;
            }

            var policy = parts[2].ToUpperInvariant() switch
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

            var flags = parts.Skip(3)
                .Where(x => x.Length > 0)
                .Select(x => x.ToLowerInvariant())
                .Where(x => x == "no-resolve")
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
