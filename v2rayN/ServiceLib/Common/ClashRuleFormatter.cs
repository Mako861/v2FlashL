namespace ServiceLib.Common;

/// <summary>
/// Formats the matched rule returned by Mihomo's /connections API. Mihomo
/// returns only the normalised rule type in <c>rule</c> and the matcher payload
/// in <c>rulePayload</c>; logical rules already carry their complete parenthesised
/// expression in the payload, so they must not be wrapped a second time.
/// </summary>
public static class ClashRuleFormatter
{
    private static readonly HashSet<string> SelfParenthesizedPayloadTypes =
        new(StringComparer.OrdinalIgnoreCase) { "AND", "OR", "NOT", "SubRules" };

    public static string Format(string? rule, string? payload)
    {
        var type = rule?.Trim();
        if (string.IsNullOrWhiteSpace(type))
        {
            return string.IsNullOrWhiteSpace(payload) ? string.Empty : payload;
        }
        if (string.IsNullOrWhiteSpace(payload))
        {
            // MATCH has an empty payload by design; the policy is in chains.
            return type;
        }
        if (SelfParenthesizedPayloadTypes.Contains(type)
            && payload.StartsWith('(') && payload.EndsWith(')'))
        {
            return type + payload;
        }
        return $"{type}({payload})";
    }

    /// <summary>Explains API limitations for rules whose internals Mihomo does not expose.</summary>
    public static string? Hint(string? rule) => rule?.Trim() switch
    {
        "Match" => "Сработало правило по умолчанию MATCH: политика указана в цепочке.",
        "RuleSet" => "Mihomo не возвращает внутреннее правило rule-set через /connections; показано имя набора.",
        "SubRules" => "Mihomo не возвращает сработавшее вложенное правило sub-rule через /connections.",
        _ => null,
    };
}
