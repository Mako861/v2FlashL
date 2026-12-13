namespace V2FlashL.KillSwitch;

/// <summary>Linux hard kill switch implemented with a dedicated nftables table.</summary>
public sealed class LinuxNftablesGuard : IEgressGuard
{
    private const string Table = KillSwitchRuleBuilder.NftTable;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private bool _armed;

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
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

    public async Task<EgressGuardResult> RecoverStaleAsync()
    {
        var result = await RunNftAsync($"delete table inet {Table}", null);
        GuardMarker.Delete();
        _armed = false;
        return result;
    }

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
