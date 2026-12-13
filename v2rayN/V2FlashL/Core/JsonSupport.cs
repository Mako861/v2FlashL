using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V2FlashL.Core;

internal static class JsonSupport
{
    public static string Hash(JsonNode node)
    {
        var canonical = Canonicalize(node);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static string Canonicalize(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            return "{" + string.Join(',', obj.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => $"\"{JsonEncodedText.Encode(x.Key)}\"" + ":" + Canonicalize(x.Value))) + "}";
        }

        if (node is JsonArray array)
        {
            return "[" + string.Join(',', array.Select(Canonicalize)) + "]";
        }

        return node?.ToJsonString() ?? "null";
    }

    public static string? String(JsonNode? node) => node is null ? null : node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToString();

    public static string? StrictString(JsonNode? node) => node is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    public static IEnumerable<string> Strings(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var value in array)
            {
                var text = String(value);
                if (!string.IsNullOrWhiteSpace(text)) yield return text;
            }
        }
        else
        {
            var text = String(node);
            if (!string.IsNullOrWhiteSpace(text)) yield return text;
        }
    }
}
