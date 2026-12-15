using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace V2FlashL.Core;

public static class MihomoConfigGenerator
{
    public const string ProxyName = "→ Xray";


    public static string Generate(MihomoGenerationInput input)
    {
        var tun = input.Tun ?? new TunSettings();
        if (tun.DnsMode is not ("fake-ip" or "redir-host")) throw new ArgumentException("Unsupported DNS enhanced mode.");
        if (tun.TunDnsMode is not (null or "disabled" or "native" or "hijack")) throw new ArgumentException("Unsupported TUN DNS mode.");
        if (Convert.FromBase64String(input.Plan.ProtectKeyBase64).Length != 16) throw new ArgumentException("AES-128 protect key must contain exactly 16 bytes.");
        if (input.ControllerPort is < 1 or > 65535 || input.ControllerPort == input.Plan.BridgePort || input.ControllerPort == input.Plan.ProtectPort)
            throw new ArgumentException("Invalid or conflicting controller port.");
        var serverValues = input.ServerDomainsOrIps ?? [];
        var report = input.ConvertedRules.Report;
        var builder = new StringBuilder();
        builder.AppendLine($"# v2Flux routing conversion: skipped={report.Skipped.Count}, incomplete={Bool(report.Incomplete)}");
        builder.AppendLine("mode: rule");
        builder.AppendLine($"ipv6: {Bool(tun.IPv6)}");
        builder.AppendLine("log-level: info");
        builder.AppendLine("enable-process: true");
        builder.AppendLine("find-process-mode: always");
        builder.AppendLine("geodata-mode: true");
        builder.AppendLine("unified-delay: true");
        builder.AppendLine($"external-controller: '127.0.0.1:{input.ControllerPort}'");
        if (input.ControllerSecret is { } secret) builder.AppendLine($"secret: {Quote(secret)}");
        builder.AppendLine("tun:");
        builder.AppendLine("  enable: true");
        builder.AppendLine($"  stack: {Quote(tun.Stack)}");
        builder.AppendLine($"  strict-route: {Bool(tun.StrictRoute)}");
        builder.AppendLine($"  auto-route: {Bool(tun.AutoRoute)}");
        builder.AppendLine("  auto-detect-interface: true");
        if (!OperatingSystem.IsMacOS()) builder.AppendLine($"  device: {Quote(tun.Device)}");
        builder.AppendLine($"  mtu: {tun.Mtu}");
        if (tun.TunDnsMode is { } tunDnsMode)
        {
            // System DNS handling of sing-tun: disabled / native / hijack.
            // This is separate from dns.enhanced-mode (fake-ip / redir-host).
            builder.AppendLine($"  dns-mode: {Quote(tunDnsMode)}");
        }
        builder.AppendLine("  dns-hijack:");
        builder.AppendLine("    - 'any:53'");
        builder.AppendLine("    - 'tcp://any:53'");
        if (tun.RouteExcludeAddress is { Count: > 0 })
        {
            builder.AppendLine("  route-exclude-address:");
            foreach (var value in tun.RouteExcludeAddress) builder.AppendLine($"    - {Quote(value)}");
        }
        builder.AppendLine("listeners:");
        builder.AppendLine("  - name: v2fl-protect");
        builder.AppendLine("    type: shadowsocks");
        builder.AppendLine("    listen: 127.0.0.1");
        builder.AppendLine($"    port: {input.Plan.ProtectPort}");
        builder.AppendLine("    cipher: 2022-blake3-aes-128-gcm");
        builder.AppendLine($"    password: {Quote(input.Plan.ProtectKeyBase64)}");
        builder.AppendLine("    udp: true");
        builder.AppendLine("    proxy: DIRECT");
        builder.AppendLine("proxies:");
        builder.AppendLine($"  - name: {Quote(ProxyName)}");
        builder.AppendLine("    type: socks5");
        builder.AppendLine("    server: 127.0.0.1");
        builder.AppendLine($"    port: {input.Plan.BridgePort}");
        builder.AppendLine($"    username: {Quote(input.Plan.BridgeUser)}");
        builder.AppendLine($"    password: {Quote(input.Plan.BridgePass)}");
        builder.AppendLine("    udp: true");
        builder.AppendLine("proxy-groups:");
        builder.AppendLine("  - name: GLOBAL");
        builder.AppendLine("    type: select");
        builder.AppendLine("    proxies:");
        builder.AppendLine($"      - {Quote(ProxyName)}");
        builder.AppendLine("dns:");
        builder.AppendLine("  enable: true");
        builder.AppendLine($"  ipv6: {Bool(tun.IPv6)}");
        builder.AppendLine($"  enhanced-mode: {tun.DnsMode}");
        builder.AppendLine($"  fake-ip-range: {Quote(tun.FakeIpRange)}");
        builder.AppendLine("  respect-rules: true");
        builder.AppendLine("  default-nameserver:");
        builder.AppendLine("    - '1.1.1.1'");
        builder.AppendLine("  direct-nameserver:");
        builder.AppendLine("    - 'https://1.1.1.1/dns-query'");
        builder.AppendLine("  nameserver:");
        builder.AppendLine("    - 'https://1.1.1.1/dns-query'");
        builder.AppendLine("  proxy-server-nameserver:");
        builder.AppendLine("    - 'https://1.1.1.1/dns-query'");
        builder.AppendLine("  fake-ip-filter:");
        builder.AppendLine("    - '+.lan'");
        builder.AppendLine("    - '+.local'");
        builder.AppendLine("    - '+.localdomain'");
        builder.AppendLine("    - 'geosite:private'");
        builder.AppendLine("    - 'localhost.ptlogin2.qq.com'");
        builder.AppendLine("    - '+.home.arpa'");
        builder.AppendLine("    - '+.localhost'");
        builder.AppendLine("    - '+.in-addr.arpa'");
        builder.AppendLine("    - '+.ip6.arpa'");
        foreach (var value in serverValues.Where(x => !IsIp(x))) builder.AppendLine($"    - {Quote(value)}");
        builder.AppendLine("rules:");
        builder.AppendLine("  #region v2Flux system rules");
        var processRule = input.XrayProcessPath.Contains('/') || input.XrayProcessPath.Contains('\\')
            ? $"PROCESS-PATH,{input.XrayProcessPath}"
            : $"PROCESS-NAME,{input.XrayProcessPath}";
        builder.AppendLine($"  - {Quote($"{processRule},DIRECT")}");
        var processName = System.IO.Path.GetFileName(input.XrayProcessPath);
        if (processRule.StartsWith("PROCESS-PATH", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(processName))
        {
            builder.AppendLine($"  - {Quote($"PROCESS-NAME,{processName},DIRECT")}");
        }
        builder.AppendLine("  - 'GEOSITE,private,DIRECT'");
        builder.AppendLine("  - 'GEOIP,private,DIRECT,no-resolve'");
        builder.AppendLine("  #endregion v2Flux system rules");
        builder.AppendLine("  #region subscription rules");
        var markerSeen = false;
        if (input.Mode != MihomoMode.Global)
        {
            foreach (var line in input.ConvertedRules.Lines)
            {
                if (line == XrayRuleConverter.UserRulesInsertion)
                {
                    AppendUserRules(builder, input.UserRules);
                    markerSeen = true;
                }
                else AppendRuleLine(builder, line);
            }
        }
        builder.AppendLine("  #endregion subscription rules");
        var fallback = ProxyName;
        if (input.Mode == MihomoMode.Global)
        {
            AppendUserRules(builder, input.GlobalUserRules, "v2Flux global rules", skipEmpty: true);
        }
        else
        {
            if (!markerSeen) AppendUserRules(builder, input.UserRules);
            if (report.Incomplete) builder.AppendLine("  # warning: incomplete routing conversion; using Xray as the fail-safe fallback.");
            else fallback = input.ConvertedRules.CatchAllPolicy ?? ProxyName;
        }
        builder.AppendLine($"  - {Quote($"MATCH,{fallback}")}");

        var yaml = builder.ToString();
        ValidateYaml(yaml);
        return yaml;
    }

    private static void AppendUserRules(StringBuilder builder, IReadOnlyList<UserRule>? rules,
        string regionName = "v2Flux user rules", bool skipEmpty = false)
    {
        var active = rules?.Where(x => x.Enabled).ToList() ?? [];
        if (skipEmpty && active.Count == 0) return;
        builder.AppendLine($"  # {regionName}: {active.Count} active");
        builder.AppendLine($"  #region {regionName}");
        for (var i = 0; i < active.Count; i++)
        {
            var rule = active[i];
            if (XrayRuleConverter.SafeComment(rule.Comment) is { } comment) builder.AppendLine($"  # {comment}");
            if (rule.Flags is { Count: > 0 })
            {
                if (rule.Flags.Any(flag => !string.Equals(flag, "no-resolve", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Only the no-resolve flag is supported for user rules.");
                if (!RuleValueUtil.SupportsNoResolve(rule.Type))
                    throw new ArgumentException("The no-resolve flag is supported only for IP-CIDR, IP-CIDR6, SRC-IP-CIDR and GEOIP user rules.");
            }
            var flags = rule.Flags is { Count: > 0 } ? "," + string.Join(',', rule.Flags) : string.Empty;
            var line = $"{rule.Type},{rule.Value},{rule.Policy}{flags}";
            ValidateRuleLine(line);
            builder.AppendLine($"  # user-rule-{i + 1}: {rule.Type} -> {rule.Policy}");
            builder.AppendLine($"  - {Quote(line)}");
        }
        builder.AppendLine($"  #endregion {regionName}");
    }

    private static void AppendRuleLine(StringBuilder builder, string line)
    {
        ValidateRuleLine(line);
        if (line.StartsWith('#')) builder.AppendLine($"  {line}");
        else builder.AppendLine($"  - {Quote(line)}");
    }

    private static void ValidateRuleLine(string line)
    {
        if (XrayRuleConverter.HasUnsafeLineCharacters(line))
            throw new ArgumentException("Mihomo rules must not contain line breaks or control characters.");
        if (line.Split(',', 2)[0].Trim().Equals("MATCH", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only the generated final rule may use MATCH.");
    }

    private static bool IsIp(string value)
    {
        var text = value.Split('/', 2)[0];
        return IPAddress.TryParse(text, out _);
    }

    private static string Quote(string value)
    {
        if (XrayRuleConverter.HasUnsafeLineCharacters(value))
            throw new ArgumentException("Mihomo YAML values must not contain line breaks or control characters.");
        return "'" + value.Replace("'", "''") + "'";
    }
    private static string Bool(bool value) => value ? "true" : "false";

    private static void ValidateYaml(string yaml)
    {
        using var reader = new StringReader(yaml);
        var stream = new YamlStream();
        stream.Load(reader);
    }
}
