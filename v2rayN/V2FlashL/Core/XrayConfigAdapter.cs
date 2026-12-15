using System.Text.Json.Nodes;
using ServiceLib.V2FlashL;

namespace V2FlashL.Core;

public static class XrayConfigAdapter
{
    public static AdaptedXrayConfig Adapt(JsonObject source, AdapterOptions options)
    {
        Validate(options);
        var config = source.DeepClone().AsObject();
        var report = new ConversionReport();
        RequireCanonicalKeys(config, "outbounds");
        var outbounds = config["outbounds"] as JsonArray ?? throw new InvalidOperationException("Xray config has no outbounds.");
        var main = outbounds.FirstOrDefault() as JsonObject ?? throw new InvalidOperationException("Xray config has no main outbound.");
        var mainTag = JsonSupport.StrictString(main["tag"]);
        if (mainTag is null && main["tag"] is not null) throw new InvalidOperationException("Main outbound tag must be a string.");
        if (string.IsNullOrWhiteSpace(mainTag)) main["tag"] = mainTag = "proxy";
        var protocols = ReadOutboundProtocols(outbounds);
        var mainProtocol = JsonSupport.StrictString(main["protocol"]);
        if (string.IsNullOrWhiteSpace(mainProtocol)) throw new InvalidOperationException("Main outbound has no protocol.");
        if (mainProtocol.Equals("freedom", StringComparison.OrdinalIgnoreCase)
            || mainProtocol.Equals("blackhole", StringComparison.OrdinalIgnoreCase)
            || mainProtocol.Equals("dns", StringComparison.OrdinalIgnoreCase))
        {
            report.Skipped.Add($"Main outbound protocol '{mainProtocol}' is a service protocol, not a remote proxy.");
            throw new InvalidOperationException(report.Skipped[0]);
        }

        if (main.Any(pair => pair.Key.Equals("proxySettings", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Main outbound has legacy proxySettings; adaptation refused to avoid protect bypass.");

        // The remaining outbounds stay in the config (e.g. for observatory).
        foreach (var outbound in outbounds.Cast<JsonObject>())
        {
            if (!outbound.TryGetPropertyValue("streamSettings", out var settings)) continue;
            if (settings is not JsonObject)
                throw new InvalidOperationException("Invalid outbound streamSettings: expected an object; refuse to avoid protect bypass.");
            if (HasTransportDownlink(settings))
                throw new InvalidOperationException("unsupported transport downlink; refuse to avoid protect bypass");
        }

        var stream = main["streamSettings"] as JsonObject ?? new JsonObject();
        main["streamSettings"] = stream;
        RequireCanonicalKeys(stream, "sockopt");
        var sockopt = stream["sockopt"] as JsonObject ?? new JsonObject();
        stream["sockopt"] = sockopt;
        RequireCanonicalKeys(sockopt, "dialerProxy", "domainStrategy");
        if (sockopt["dialerProxy"] is not null)
        {
            report.Skipped.Add("Main outbound already has streamSettings.sockopt.dialerProxy; adaptation refused.");
            throw new InvalidOperationException(report.Skipped[0]);
        }
        sockopt["dialerProxy"] = "v2fl-protect";
        sockopt["domainStrategy"] = "AsIs";

        foreach (var keyName in new[] { "env", "api", "metrics", "stats", "reverse" })
        {
            if (RemoveKeyVariants(config, keyName)) report.Warnings.Add($"Removed Xray top-level '{keyName}' from subscription config.");
        }
        if (RemoveKeyVariants(config, "log")) report.Warnings.Add("Replaced Xray top-level 'log' with warning level and no output files.");
        config["log"] = new JsonObject { ["loglevel"] = "warning" };

        RemoveKeyVariants(config, "inbounds");
        config["inbounds"] = new JsonArray(CreateBridgeInbound(options));

        // Secondary outbounds and observatory are kept for client-side
        // balancing. Product assumption: balancers never select a DIRECT
        // outbound, so the bridge/protect path stays the only egress for
        // proxied traffic.
        outbounds.Add(CreateProtectOutbound(options));
        RemoveKeyVariants(config, "routing");
        config["routing"] = new JsonObject
        {
            ["rules"] = new JsonArray(new JsonObject
            {
                ["type"] = "field",
                ["inboundTag"] = new JsonArray(V2FlashLConstants.BridgeInboundTag),
                ["outboundTag"] = mainTag
            })
        };

        var sourceHash = string.IsNullOrWhiteSpace(options.SourceHash) ? JsonSupport.Hash(source) : options.SourceHash;
        var key = Convert.ToBase64String(options.ProtectKey);
        var plan = new BridgePlan(options.BridgePort, options.BridgeUser, options.BridgePass, options.ProtectPort, key, mainTag, mainProtocol, sourceHash);
        report.Converted.Add("Created authenticated SOCKS bridge inbound.");
        report.Converted.Add("Added Shadowsocks 2022 protect outbound and dialerProxy.");
        return new(config, plan, report) { OutboundProtocols = protocols };
    }

    private static IReadOnlyDictionary<string, string> ReadOutboundProtocols(JsonArray outbounds)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        var protocols = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in outbounds)
        {
            if (node is not JsonObject outbound) throw new InvalidOperationException("Xray outbound must be an object.");
            RequireCanonicalKeys(outbound, "tag", "protocol", "streamSettings");
            if (outbound["tag"] is { } tagNode && JsonSupport.StrictString(tagNode) is null)
                throw new InvalidOperationException("Xray outbound tag must be a string.");
            var tag = JsonSupport.StrictString(outbound["tag"]);
            if (string.IsNullOrEmpty(tag)) continue;
            if (tag == "v2fl-protect") throw new InvalidOperationException("Reserved protect outbound tag.");
            if (!tags.Add(tag)) throw new InvalidOperationException("Duplicate Xray outbound tag.");
            if (JsonSupport.StrictString(outbound["protocol"]) is { } protocol && !string.IsNullOrWhiteSpace(protocol))
                protocols.Add(tag, protocol);
        }
        return protocols.AsReadOnly();
    }

    // Xray's JSON decoder accepts case-insensitive property aliases. Refuse aliases
    // of fields that we validate or enforce, so a later key can't override them.
    private static void RequireCanonicalKeys(JsonObject obj, params string[] names)
    {
        foreach (var (key, _) in obj)
        {
            foreach (var name in names)
            {
                if (key != name && key.Equals(name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Xray outbound config must use canonical '{name}' property spelling.");
            }
        }
    }

    private static bool RemoveKeyVariants(JsonObject obj, string name)
    {
        var keys = obj.Select(pair => pair.Key).Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in keys) obj.Remove(key);
        return keys.Count > 0;
    }

    private static bool HasTransportDownlink(JsonNode? settings, bool inXhttp = false) => settings switch
    {
        JsonObject obj => obj.Any(pair =>
            (inXhttp && pair.Key.Equals("downloadSettings", StringComparison.OrdinalIgnoreCase)) ||
            HasTransportDownlink(pair.Value, inXhttp ||
                pair.Key.Equals("xhttpSettings", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("splithttpSettings", StringComparison.OrdinalIgnoreCase))),
        JsonArray array => array.Any(node => HasTransportDownlink(node, inXhttp)),
        _ => false
    };

    private static JsonObject CreateBridgeInbound(AdapterOptions options) => new()
    {
        ["tag"] = V2FlashLConstants.BridgeInboundTag,
        ["listen"] = "127.0.0.1",
        ["port"] = options.BridgePort,
        ["protocol"] = "socks",
        ["settings"] = new JsonObject
        {
            ["auth"] = "password",
            ["udp"] = true,
            ["accounts"] = new JsonArray(new JsonObject { ["user"] = options.BridgeUser, ["pass"] = options.BridgePass })
        },
        ["sniffing"] = new JsonObject { ["enabled"] = false }
    };

    private static JsonObject CreateProtectOutbound(AdapterOptions options) => new()
    {
        ["tag"] = "v2fl-protect",
        ["protocol"] = "shadowsocks",
        ["settings"] = new JsonObject
        {
            ["servers"] = new JsonArray(new JsonObject
            {
                ["address"] = "127.0.0.1",
                ["port"] = options.ProtectPort,
                ["method"] = "2022-blake3-aes-128-gcm",
                ["password"] = Convert.ToBase64String(options.ProtectKey)
            })
        }
    };

    private static void Validate(AdapterOptions options)
    {
        if (options.BridgePort is < 1 or > 65535 || options.ProtectPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(options), "Ports must be valid.");
        if (string.IsNullOrWhiteSpace(options.BridgeUser) || string.IsNullOrWhiteSpace(options.BridgePass)) throw new ArgumentException("Bridge credentials are required.");
        if (options.BridgePort == options.ProtectPort) throw new ArgumentException("Bridge and protect ports must differ.");
        if (options.ProtectKey.Length != 16) throw new ArgumentException("AES-128 protect key must contain exactly 16 bytes.");
    }
}
