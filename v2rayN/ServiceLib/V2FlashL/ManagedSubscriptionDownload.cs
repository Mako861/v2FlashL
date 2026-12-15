using ServiceLib.Handler.Fmt;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ServiceLib.Tests")]

namespace ServiceLib.V2FlashL;

/// <summary>Negotiates each managed document independently without changing the saved subscription type or UA.</summary>
internal static class ManagedSubscriptionDownload
{
    internal readonly record struct Result(string Content, bool UsedFallback);

    internal static async Task<Result> Download(string url, bool managed, string userAgent,
        Func<string, string, Task<string>> download)
    {
        var first = await download(url, managed ? V2FlashLConstants.UserAgentV2FlashL : userAgent);
        if (!managed || string.IsNullOrWhiteSpace(first)) return new(first, false);

        var configs = V2rayFmt.ParseManagedSubscription(first);
        // A malformed response is an error, not evidence that the provider supports a different UA.
        if (configs.Count == 0) return new(string.Empty, false);
        if (configs.All(HasForkRules)) return new(first, false);

        var fallback = await download(url, V2FlashLConstants.UserAgentV2RayN);
        return !string.IsNullOrWhiteSpace(fallback) && V2rayFmt.ParseManagedSubscription(fallback).Count > 0
            ? new(fallback, true) : new(string.Empty, false);
    }

    internal static void NotifyFallback(bool usedFallback, bool imported, Action<string> notify)
    {
        if (usedFallback && imported)
            notify("Правила v2Flux не найдены. Подписка запрошена с UA v2RayN и будет адаптирована для v2Flux при запуске профиля.");
    }

    private static bool HasForkRules(JsonObject config)
    {
        if ((config["routing"] as JsonObject)?["rules"] is not JsonArray rules) return false;
        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            if (rule["ruleTag"] is JsonValue tag && tag.TryGetValue<string>(out var text) &&
                text.Contains(V2FlashLConstants.UserRulesMarker, StringComparison.OrdinalIgnoreCase)) return true;
            var process = rule["process"];
            IEnumerable<JsonNode?> values = process is JsonArray array ? array : new[] { process };
            if (values.Any(value => value is JsonValue v && v.TryGetValue<string>(out var matcher) &&
                (matcher.StartsWith("regexp:", StringComparison.OrdinalIgnoreCase) ||
                 matcher.StartsWith("path-regexp:", StringComparison.OrdinalIgnoreCase)))) return true;
        }
        return false;
    }
}
