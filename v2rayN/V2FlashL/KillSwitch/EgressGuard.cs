using System.Diagnostics;
using System.Text;

namespace V2FlashL.KillSwitch;

/// <summary>Options for arming the OS-level egress guard.</summary>
public sealed record EgressGuardOptions(
    string TunDeviceName,
    string MihomoPath,
    bool AllowLan,
    bool AllowDhcp);

public sealed record EgressGuardResult(bool Ok, string Message)
{
    public static EgressGuardResult Success(string message = "ok") => new(true, message);
    public static EgressGuardResult Failure(string message) => new(false, message);
}

/// <summary>
/// OS-level egress guard (hard kill switch). While armed, traffic is only
/// allowed to loopback, the TUN interface and (optionally) LAN; everything else
/// is dropped. Implementations must be idempotent and safe to call twice.
/// </summary>
public interface IEgressGuard
{
    bool IsArmed { get; }
    string PlatformName { get; }
    Task<EgressGuardResult> ArmAsync(EgressGuardOptions options);
    Task<EgressGuardResult> DisarmAsync();
    /// <summary>Removes rules left behind by a previous crashed run.</summary>
    Task<EgressGuardResult> RecoverStaleAsync();
}

public static class EgressGuardFactory
{
    public static IEgressGuard Create()
        => OperatingSystem.IsWindows() ? new WindowsWfpGuard()
            : OperatingSystem.IsLinux() ? new LinuxNftablesGuard()
            : OperatingSystem.IsMacOS() ? new MacOsPfGuard()
            : new UnsupportedGuard();
}

/// <summary>Runs an external firewall utility with a script on stdin.</summary>
internal static class FirewallCommand
{
    public static async Task<EgressGuardResult> RunAsync(string fileName, string arguments, string? stdin = null,
        TimeSpan? timeout = null, int maxOutputChars = 200)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardInput = stdin is not null,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            process.Start();
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin);
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
            }
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return EgressGuardResult.Failure($"{fileName}: timeout");
            }
            var output = (await outputTask).Trim();
            var error = (await errorTask).Trim();
            if (process.ExitCode != 0)
            {
                return EgressGuardResult.Failure($"{fileName}: exit {process.ExitCode} {Truncate(error, maxOutputChars)}");
            }
            return EgressGuardResult.Success(string.IsNullOrEmpty(output) ? "ok" : Truncate(output, maxOutputChars));
        }
        catch (Exception ex)
        {
            return EgressGuardResult.Failure($"{fileName}: {ex.GetType().Name}");
        }
    }

    private static string Truncate(string text, int max)
        => max <= 0 || text.Length <= max ? text : text[..max];
}

/// <summary>No-op guard for unsupported platforms.</summary>
public sealed class UnsupportedGuard : IEgressGuard
{
    public bool IsArmed => false;
    public string PlatformName => "unsupported";
    public Task<EgressGuardResult> ArmAsync(EgressGuardOptions options)
        => Task.FromResult(EgressGuardResult.Failure("hard kill switch is not supported on this OS"));
    public Task<EgressGuardResult> DisarmAsync() => Task.FromResult(EgressGuardResult.Success());
    public Task<EgressGuardResult> RecoverStaleAsync() => Task.FromResult(EgressGuardResult.Success());
}

/// <summary>Testable rule text builders for the supported platforms.</summary>
public static class KillSwitchRuleBuilder
{
    public const string NftTable = "v2flashl";
    /// <summary>
    /// Anchor under Apple's own anchor point. The stock macOS /etc/pf.conf
    /// evaluates <c>anchor "com.apple/*"</c>, so a root-level anchor such as
    /// plain "v2flashl" would be loaded but never evaluated.
    /// </summary>
    public const string PfAnchor = "com.apple/000.v2flashl";

    public static string BuildNftablesScript(EgressGuardOptions options)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"table inet {NftTable} {{");
        builder.AppendLine("  chain output {");
        builder.AppendLine("    type filter hook output priority 0; policy drop;");
        builder.AppendLine("    oifname \"lo\" accept");
        builder.AppendLine($"    oifname \"{SanitizeIfName(options.TunDeviceName)}\" accept");
        // The privileged core creates the protected egress (SS2022 protect listener
        // dials the server). It runs as root because TUN requires it; this permits
        // root egress only while the guard is armed.
        builder.AppendLine("    meta skuid 0 accept");
        if (options.AllowLan)
        {
            builder.AppendLine("    ip daddr { 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16 } accept");
            builder.AppendLine("    ip6 daddr { fc00::/7, fe80::/10 } accept");
            builder.AppendLine("    ip daddr 224.0.0.0/4 accept");
            builder.AppendLine("    ip6 daddr ff02::/16 accept");
        }
        if (options.AllowDhcp)
        {
            builder.AppendLine("    udp dport { 67, 68 } accept");
        }
        builder.AppendLine("  }");
        builder.AppendLine("}");
        return builder.ToString();
    }

    public static string BuildPfRules(EgressGuardOptions options)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# v2FlashL hard kill switch");
        // Permit rules come first and the catch-all block is quick, so the
        // anchor result is final and cannot be overridden by later main rules
        // (pf uses last-match semantics).
        builder.AppendLine("pass out quick on lo0 all");
        builder.AppendLine("pass out quick user root all");
        // Application traffic is routed into the utun device before policy routing.
        for (var i = 0; i < 16; i++)
        {
            builder.AppendLine($"pass out quick on utun{i} all");
        }
        if (options.AllowLan)
        {
            builder.AppendLine("pass out quick to 10.0.0.0/8 all");
            builder.AppendLine("pass out quick to 172.16.0.0/12 all");
            builder.AppendLine("pass out quick to 192.168.0.0/16 all");
            builder.AppendLine("pass out quick to 169.254.0.0/16 all");
            builder.AppendLine("pass out quick to fc00::/7 all");
            builder.AppendLine("pass out quick to fe80::/10 all");
            builder.AppendLine("pass out quick to 224.0.0.0/4 all");
            builder.AppendLine("pass out quick to ff02::/16 all");
        }
        if (options.AllowDhcp)
        {
            builder.AppendLine("pass out quick proto udp from any port 68 to any port 67");
        }
        builder.AppendLine("block drop out quick all");
        return builder.ToString();
    }

    /// <summary>
    /// True when the main pf ruleset actually evaluates the anchor. A loaded
    /// anchor that is not referenced by the main ruleset is inert, so the guard
    /// must not report itself armed in that case.
    /// </summary>
    public static bool IsPfAnchorReachable(string anchorName, string? mainRules)
    {
        if (string.IsNullOrWhiteSpace(anchorName) || string.IsNullOrWhiteSpace(mainRules))
        {
            return false;
        }
        foreach (var raw in mainRules.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            // A quick rule before the anchor point bypasses the anchor.
            if (line.StartsWith("pass ", StringComparison.Ordinal)
                && line.Contains(" quick", StringComparison.Ordinal))
            {
                return false;
            }
            if (!line.StartsWith("anchor ", StringComparison.Ordinal))
            {
                continue;
            }
            var firstQuote = line.IndexOf('"');
            var lastQuote = line.LastIndexOf('"');
            if (firstQuote < 0 || lastQuote <= firstQuote)
            {
                continue;
            }
            var pattern = line[(firstQuote + 1)..lastQuote];
            if (MatchesPfAnchorPattern(pattern, anchorName))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesPfAnchorPattern(string pattern, string anchorName)
    {
        var name = anchorName.Trim('/');
        var rule = pattern.Trim('/');
        if (rule.Length == 0)
        {
            return false;
        }
        if (!rule.Contains('*'))
        {
            return string.Equals(rule, name, StringComparison.Ordinal);
        }
        var prefix = rule[..rule.IndexOf('*')];
        return name.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string SanitizeIfName(string name)
    {
        var safe = new string((name ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.').ToArray());
        return safe.Length == 0 ? "v2flashl_tun" : safe;
    }
}
