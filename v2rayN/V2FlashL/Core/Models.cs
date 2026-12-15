using System.Text.Json.Nodes;

namespace V2FlashL.Core;

public sealed record UserRulesMarker(int StartIndex, int EndIndex, string? StartTag, string? EndTag)
{
    public bool IsRange => EndIndex > StartIndex;
}

public sealed record XrayPayloadItem(
    JsonObject Source,
    string Remarks,
    string MainOutboundTag,
    string MainOutboundProtocol,
    UserRulesMarker? UserRulesMarker,
    string SourceHash)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed class ConversionReport
{
    public List<string> Converted { get; } = [];
    public List<string> Skipped { get; } = [];
    public List<string> Warnings { get; } = [];
    public bool Incomplete { get; set; }
}

public sealed record BridgePlan(
    int BridgePort,
    string BridgeUser,
    string BridgePass,
    int ProtectPort,
    string ProtectKeyBase64,
    string MainTag,
    string MainProtocol,
    string SourceHash);

public sealed record AdapterOptions(
    int BridgePort,
    string BridgeUser,
    string BridgePass,
    int ProtectPort,
    byte[] ProtectKey,
    string SourceHash = "");

public sealed record AdaptedXrayConfig(JsonObject Config, BridgePlan Plan, ConversionReport Report)
{
    public IReadOnlyDictionary<string, string> OutboundProtocols { get; init; } =
        System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
    public IReadOnlyList<string> Warnings => Report.Warnings;
}

public sealed record ConvertedRules(List<string> Lines, ConversionReport Report, string? CatchAllPolicy = null)
{
    public bool HasRules => Lines.Any(line => !line.StartsWith('#'));
}

public enum MihomoMode
{
    Rule,
    Global
}

public sealed record TunSettings(
    string Stack = "mixed",
    bool StrictRoute = true,
    int Mtu = 9000,
    string DnsMode = "fake-ip",
    IReadOnlyList<string>? RouteExcludeAddress = null,
    string Device = "v2flashl_tun",
    string FakeIpRange = "198.18.0.1/16",
    bool AutoRoute = true,
    bool IPv6 = false,
    string? TunDnsMode = null);

public sealed record UserRule(
    string Type,
    string Value,
    string Policy,
    IReadOnlyList<string>? Flags = null,
    string? Comment = null,
    bool Enabled = true);

public sealed record MihomoGenerationInput(
    BridgePlan Plan,
    ConvertedRules ConvertedRules,
    IReadOnlyList<UserRule>? UserRules = null,
    MihomoMode Mode = MihomoMode.Rule,
    TunSettings? Tun = null,
    IReadOnlyList<string>? ServerDomainsOrIps = null,
    int ControllerPort = 9090,
    string XrayProcessPath = "xray",
    string? ControllerSecret = null,
    IReadOnlyList<UserRule>? GlobalUserRules = null)
{
    public override string ToString() => $"{nameof(MihomoGenerationInput)} {{ Mode = {Mode}, ControllerPort = {ControllerPort} }}";
}
