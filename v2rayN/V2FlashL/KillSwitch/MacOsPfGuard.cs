namespace V2FlashL.KillSwitch;

/// <summary>
/// macOS hard kill switch implemented with a dedicated pf anchor. Experimental:
/// requires an enabled pf and root/sudo (see docs/hard-kill-switch.md).
/// </summary>
public sealed class MacOsPfGuard : IEgressGuard
{
    private const string Anchor = KillSwitchRuleBuilder.PfAnchor;
    private volatile bool _armed;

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

        // A loaded anchor that the main ruleset never evaluates is inert.
        // Verify both that our rules are present and that the stock main
        // ruleset reaches the anchor; otherwise report failure, not "armed".
        var loaded = await RunPfAsync($"-a {Anchor} -s rules");
        if (!loaded.Ok || !loaded.Message.Contains("block drop out", StringComparison.Ordinal))
        {
            await RunPfAsync($"-a {Anchor} -F rules");
            return EgressGuardResult.Failure("pf anchor rules were not applied: " + loaded.Message);
        }
        var mainRules = await RunPfAsync("-s rules", int.MaxValue);
        if (!mainRules.Ok || !KillSwitchRuleBuilder.IsPfAnchorReachable(Anchor, mainRules.Message))
        {
            await RunPfAsync($"-a {Anchor} -F rules");
            return EgressGuardResult.Failure(
                $"pf anchor {Anchor} is loaded but the main ruleset does not evaluate it; " +
                "add `anchor \"com.apple/*\"` to /etc/pf.conf or update macOS pf configuration");
        }

        GuardMarker.Write();
        _armed = true;
        return EgressGuardResult.Success("pf guard armed");
    }

    public async Task<EgressGuardResult> DisarmAsync()
    {
        var result = await RunPfAsync($"-a {Anchor} -F rules");
        if (!result.Ok) return result;
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

    public Task<EgressGuardResult> RecoverStaleAsync() => DisarmAsync();

    private static async Task<EgressGuardResult> RunPfAsync(string arguments, int maxOutputChars = 200)
    {
        if (Environment.IsPrivilegedProcess)
        {
            return await FirewallCommand.RunAsync("pfctl", arguments, maxOutputChars: maxOutputChars);
        }
        return await FirewallCommand.RunAsync("sudo", $"-n pfctl {arguments}", maxOutputChars: maxOutputChars);
    }
}
