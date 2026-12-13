using System.Text.Json;
using System.Text.Json.Nodes;

namespace V2FlashL.Core;

public static class XrayPayloadParser
{
    private const string Marker = "USER_CUSTOM_RULES";

    public static IReadOnlyList<XrayPayloadItem> Parse(string json)
    {
        var root = JsonNode.Parse(json) ?? throw new JsonException("Payload is empty.");
        if (root is JsonObject obj) return [ParseItem(obj)];
        if (root is not JsonArray array) throw new JsonException("Payload must be a JSON object or array.");

        var items = new List<XrayPayloadItem>();
        var warnings = new List<string>();
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JsonObject source)
            {
                warnings.Add($"Payload item {index}: not an object; skipped.");
                continue;
            }
            try
            {
                items.Add(ParseItem(source));
            }
            catch (JsonException ex)
            {
                warnings.Add($"Payload item {index}: {ex.Message} Skipped.");
            }
            catch (ArgumentException)
            {
                // JsonObject materializes its properties lazily and throws on duplicate keys.
                warnings.Add($"Payload item {index}: invalid JSON object properties; skipped.");
            }
        }
        if (items.Count == 0)
        {
            var reason = warnings.Count > 0 ? $" {warnings[0]}" : " The array is empty.";
            throw new JsonException("Payload array has no valid Xray configurations." + reason);
        }
        return warnings.Count == 0 ? items : items.Select(item => item with { Warnings = [.. warnings, .. item.Warnings] }).ToList();
    }

    internal static UserRulesMarker? DetectMarker(JsonArray? rules, List<string>? warnings = null)
    {
        if (rules is null) return null;
        var markers = rules.Select((node, index) => (Index: index, Tag: node is JsonObject rule ? JsonSupport.StrictString(rule["ruleTag"]) : null))
            .Where(x => ContainsMarker(x.Tag))
            .Select(x => (x.Index, x.Tag, Kind: ClassifyMarker(x.Tag!)))
            .ToList();
        if (markers.Count == 0) return null;

        // The first marker owns the insertion position, including an orphan endpoint.
        var first = markers[0];
        var endPosition = first.Kind == MarkerKind.Start ? markers.FindIndex(1, x => x.Kind == MarkerKind.End) : -1;
        var end = endPosition >= 0 ? markers[endPosition] : first;
        if (endPosition >= 0)
            warnings?.Add($"Rules {first.Index}–{end.Index}: legacy START/END user rules range will be replaced.");
        else if (first.Kind != MarkerKind.Single)
            warnings?.Add($"Rule {first.Index}: orphan user rules {first.Kind.ToString().ToUpperInvariant()} marker; using this insertion position.");

        for (var i = 1; i < markers.Count; i++)
        {
            if (i == endPosition) continue;
            warnings?.Add($"Rule {markers[i].Index}: duplicate or unmatched user rules marker ignored; using position {first.Index}.");
        }
        return new(first.Index, end.Index, first.Tag, end.Tag);
    }

    private static XrayPayloadItem ParseItem(JsonObject source)
    {
        var outbound = (source["outbounds"] as JsonArray)?.FirstOrDefault() as JsonObject
            ?? throw new JsonException("Xray config has no main outbound.");
        var tag = JsonSupport.StrictString(outbound["tag"]);
        if (string.IsNullOrWhiteSpace(tag)) tag = "proxy";
        var protocol = JsonSupport.StrictString(outbound["protocol"]);
        if (string.IsNullOrWhiteSpace(protocol)) throw new JsonException("Main outbound has no protocol.");
        var remarks = JsonSupport.String(source["remarks"])
            ?? JsonSupport.String(source["remark"])
            ?? JsonSupport.String(source["ps"])
            ?? string.Empty;
        var warnings = new List<string>();
        var marker = DetectMarker((source["routing"] as JsonObject)?["rules"] as JsonArray, warnings);
        return new(source, remarks, tag, protocol, marker, JsonSupport.Hash(source)) { Warnings = warnings.AsReadOnly() };
    }

    internal static bool ContainsMarker(string? tag) => tag?.Contains(Marker, StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsEnd(string? tag) => ContainsMarker(tag) && ClassifyMarker(tag!) == MarkerKind.End;

    private static MarkerKind ClassifyMarker(string tag)
    {
        var markerIndex = tag.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        var before = tag[..markerIndex].TrimEnd('_', '-', ' ', ':');
        var after = tag[(markerIndex + Marker.Length)..].TrimStart('_', '-', ' ', ':');
        foreach (var (word, kind) in new[] { ("START", MarkerKind.Start), ("END", MarkerKind.End) })
        {
            if ((after.StartsWith(word, StringComparison.OrdinalIgnoreCase) && (after.Length == word.Length || !char.IsLetterOrDigit(after[word.Length]))) ||
                (before.EndsWith(word, StringComparison.OrdinalIgnoreCase) && (before.Length == word.Length || !char.IsLetterOrDigit(before[^(word.Length + 1)]))))
                return kind;
        }
        return MarkerKind.Single;
    }

    private enum MarkerKind { Single, Start, End }
}
