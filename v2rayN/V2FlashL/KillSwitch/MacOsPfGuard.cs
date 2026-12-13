using System.Diagnostics;

namespace V2FlashL.KillSwitch;

/// <summary>
/// macOS hard kill switch implemented with a dedicated pf anchor. Experimental:
/// requires an enabled pf and root/sudo (see docs/hard-kill-switch.md).
/// </summary>
public sealed class MacOsPfGuard : IEgressGuard
{
    private const string Anchor = KillSwitchRuleBuilder.PfAnchor;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private bool _armed;

    public bool IsArmed => _armed;
    public string PlatformName => "macos/pf";

    public async Task<EgressGuardResult> ArmAsync(EgressGuardOptions options)
    {
        var status = await FirewallCommand.RunAsync(Environment.IsPrivilegedProcess ? "pfctl" : "sudo",
            Environment.IsPrivilegedProcess ? "-s info" : "-n pfctl -s info");
        if (!status.Ok)
        {
            return EgressGuardResult.Failure("pfctl is unavailable: " + status.Message);
        }
        if (status.Message.Contains("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return EgressGuardResult.Failure("pf is disabled; enable it manually (pfctl -e) before using hard kill switch");
        }

        var rules = KillSwitchRuleBuilder.BuildPfRules(options);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"v2flashl-pf-{Guid.NewGuid():N}.conf");
        EgressGuardResult result;
        try
        {
            await File.WriteAllTextAsync(path, rules);
            result = await RunPfAsync($"-a {Anchor} -f \"{path}\"");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
        if (!result.Ok) return result;
        GuardMarker.Write();
        _armed = true;
        return EgressGuardResult.Success("pf guard armed");
    }

    public async Task<EgressGuardResult> DisarmAsync()
    {
        var result = await RunPfAsync($"-a {Anchor} -F rules");
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

    public async Task<EgressGuardResult> RecoverStaleAsync()
    {
        var result = await RunPfAsync($"-a {Anchor} -F rules");
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

    private static async Task<EgressGuardResult> RunPfAsync(string arguments)
    {
        if (Environment.IsPrivilegedProcess)
        {
            return await FirewallCommand.RunAsync("pfctl", arguments);
        }
        return await FirewallCommand.RunAsync("sudo", $"-n pfctl {arguments}");
    }
}
