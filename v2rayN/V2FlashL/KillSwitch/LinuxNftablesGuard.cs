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
        // Recreate the table so a previous partial run cannot interfere.
        await RunNftAsync($"delete table inet {Table}", null);
        var script = KillSwitchRuleBuilder.BuildNftablesScript(options);
        var result = await RunNftAsync($"-f -", script);
        if (!result.Ok)
        {
            await RunNftAsync($"delete table inet {Table}", null);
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

    private static async Task<EgressGuardResult> RunNftAsync(string arguments, string? stdin)
    {
        if (Environment.IsPrivilegedProcess)
        {
            return await FirewallCommand.RunAsync("nft", arguments, stdin);
        }
        // TUN already requires elevated privileges; try non-interactive sudo.
        return await FirewallCommand.RunAsync("sudo", $"-n nft {arguments}", stdin);
    }
}
