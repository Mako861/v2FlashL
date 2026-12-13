namespace V2FlashL.KillSwitch;

/// <summary>Linux hard kill switch implemented with a dedicated nftables table.</summary>
public sealed class LinuxNftablesGuard : IEgressGuard
{
    private const string Table = KillSwitchRuleBuilder.NftTable;
    private volatile bool _armed;

    public bool IsArmed => _armed;
    public string PlatformName => "linux/nftables";

    public async Task<EgressGuardResult> ArmAsync(EgressGuardOptions options)
    {
        // Apply delete + create as one nft transaction: either the old table
        // stays untouched (no unprotected window, no lost previous rules) or
        // the new ruleset replaces it atomically.
        var existing = await RunNftAsync($"list table inet {Table}", null);
        var script = (existing.Ok ? $"delete table inet {Table}\n" : string.Empty)
            + KillSwitchRuleBuilder.BuildNftablesScript(options);
        var result = await RunNftAsync("-f -", script);
        if (!result.Ok)
        {
            // Keep the platform's real state rather than assuming disarmed.
            _armed = (await RunNftAsync($"list table inet {Table}", null)).Ok;
            return result;
        }
        GuardMarker.Write();
        _armed = true;
        return EgressGuardResult.Success("nftables guard armed");
    }

    public async Task<EgressGuardResult> DisarmAsync()
    {
        var result = await RunNftAsync($"delete table inet {Table}", null);
        if (!result.Ok)
        {
            // Deleting an absent table returns ENOENT on older nft versions.
            // Confirm absence separately; permission/command failures are not success.
            if (!result.Message.Contains("No such file or directory", StringComparison.Ordinal)) return result;
            var query = $"list table inet {Table}";
            var probe = await RunNftAsync(query, null);
            if (probe.Ok || !probe.Message.Contains("No such file or directory", StringComparison.Ordinal)
                || !probe.Message.Contains(query, StringComparison.Ordinal)) return result;
            result = EgressGuardResult.Success("nftables guard already disarmed");
        }
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

    public Task<EgressGuardResult> RecoverStaleAsync() => DisarmAsync();

    private static async Task<EgressGuardResult> RunNftAsync(string arguments, string? stdin, int maxOutputChars = 200)
    {
        if (Environment.IsPrivilegedProcess)
        {
            return await FirewallCommand.RunAsync("nft", arguments, stdin, maxOutputChars: maxOutputChars);
        }
        // TUN may have been started with an interactive sudo password while this
        // process is not root; sudo -n would then fail to arm the guard. Pass the
        // already obtained password on stdin (never on the command line).
        var password = ServiceLib.Manager.AppManager.Instance.LinuxSudoPwd;
        if (!string.IsNullOrEmpty(password))
        {
            var payload = password + "\n" + (stdin ?? string.Empty);
            return await FirewallCommand.RunAsync("sudo", $"-S nft {arguments}", payload, maxOutputChars: maxOutputChars);
        }
        return await FirewallCommand.RunAsync("sudo", $"-n nft {arguments}", stdin, maxOutputChars: maxOutputChars);
    }
}
