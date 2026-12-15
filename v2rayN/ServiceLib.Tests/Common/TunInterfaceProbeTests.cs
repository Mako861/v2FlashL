namespace ServiceLib.Tests.Common;

/// <summary>
/// TUN readiness must be based on adapter presence, not OperationalStatus:
/// Wintun on Windows can report Down/Unknown while the tunnel is usable.
/// </summary>
public class TunInterfaceProbeTests
{
    [Test]
    [Arguments("v2flashl_tun", "Wintun Userspace Tunnel")]
    [Arguments("v2flashl_tun 2", null)]
    [Arguments(null, "Wintun Userspace Tunnel (v2flashl_tun)")]
    public async Task MatchesAdapter_PresenceByAliasOrDescription(string? name, string? description)
    {
        await Assert.That(TunInterfaceProbe.MatchesAdapter(name, description, "v2flashl_tun")).IsTrue();
    }

    [Test]
    [Arguments("Ethernet", "Intel(R) Ethernet Connection")]
    [Arguments("WLAN", "Wireless")]
    [Arguments("", "")]
    [Arguments(null, null)]
    public async Task MatchesAdapter_ForeignAdapters_AreRejected(string? name, string? description)
    {
        await Assert.That(TunInterfaceProbe.MatchesAdapter(name, description, "v2flashl_tun")).IsFalse();
    }
}
