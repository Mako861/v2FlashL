namespace ServiceLib.Tests.Common;

/// <summary>
/// Port helpers must detect occupied loopback ports (TCP and UDP), report
/// release, and never hand out an occupied port from GetFreePort.
/// Every test binds its own loopback port, so no fixed "foreign" ports are
/// touched; the class is serialized to avoid cross-test port reuse races.
/// </summary>
[NotInParallel]
public class PortUtilsTests
{
    [Test]
    public async Task IsPortInUse_InvalidAndZeroPorts_AreFalse()
    {
        await PortUtils.IsPortInUse(0).Should().BeFalse();
        await PortUtils.IsPortInUse(-1).Should().BeFalse();
        await PortUtils.IsPortInUse(65536).Should().BeFalse();
        await Utils.IsPortInUse(0).Should().BeFalse();
    }

    [Test]
    public async Task IsPortInUse_TcpListener_DetectedAndReleased()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            await PortUtils.IsPortInUse(port).Should().BeTrue();
            await Utils.IsPortInUse(port).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }

        await (await IsPortFreeAsync(port, TimeSpan.FromSeconds(3))).Should().BeTrue();
        await PortUtils.IsPortInUse(port).Should().BeFalse();
    }

    [Test]
    public async Task IsPortInUse_UdpClient_DetectedAndReleased()
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        try
        {
            await PortUtils.IsPortInUse(port).Should().BeTrue();
        }
        finally
        {
            udp.Dispose();
        }

        await (await IsPortFreeAsync(port, TimeSpan.FromSeconds(3))).Should().BeTrue();
        await PortUtils.IsPortInUse(port).Should().BeFalse();
    }

    [Test]
    public async Task WaitForPortFreeAsync_ReturnsFalseWhilePortStaysBusy()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var free = await PortUtils.WaitForPortFreeAsync(port, TimeSpan.FromMilliseconds(350));
            await free.Should().BeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task WaitForPortFreeAsync_ReturnsTrueAsSoonAsPortIsReleased()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var wait = PortUtils.WaitForPortFreeAsync(port, TimeSpan.FromSeconds(5));
            await Task.Delay(250);
            await wait.IsCompleted.Should().BeFalse();

            listener.Stop();
            var free = await wait;
            await free.Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task WaitForPortFreeAsync_FreePort_ReturnsTrueImmediately()
    {
        var port = AllocateAndReleaseLoopbackPort();
        var free = await PortUtils.WaitForPortFreeAsync(port, TimeSpan.FromSeconds(2));
        await free.Should().BeTrue();
    }

    [Test]
    public async Task WaitForPortsFreeAsync_WaitsForAllPortsAndIgnoresZero()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        try
        {
            var whileBothBusy = await PortUtils.WaitForPortsFreeAsync([tcpPort, udpPort], TimeSpan.FromMilliseconds(300));
            await whileBothBusy.Should().BeFalse();

            var wait = PortUtils.WaitForPortsFreeAsync([0, tcpPort, udpPort], TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            tcp.Stop();
            await Task.Delay(200);
            await wait.IsCompleted.Should().BeFalse();

            udp.Dispose();
            var allFree = await wait;
            await allFree.Should().BeTrue();
        }
        finally
        {
            tcp.Stop();
            udp.Dispose();
        }
    }

    [Test]
    public async Task WaitForPortsFreeAsync_EmptyOrZeroOnly_ReturnsTrue()
    {
        await (await PortUtils.WaitForPortsFreeAsync([], TimeSpan.Zero)).Should().BeTrue();
        await (await PortUtils.WaitForPortsFreeAsync([0, -5, 70000], TimeSpan.Zero)).Should().BeTrue();
        await (await Utils.WaitForPortsFreeAsync([], TimeSpan.Zero)).Should().BeTrue();
    }

    [Test]
    public async Task WaitForPortFreeAsync_Cancelled_ReturnsFalseWithoutThrowing()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var free = await PortUtils.WaitForPortFreeAsync(port, TimeSpan.FromSeconds(5), cts.Token);
            await free.Should().BeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task GetFreePort_WhenDefaultIsTcpOccupied_ReturnsAnotherFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var occupied = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var port = Utils.GetFreePort(occupied);
            await (port != occupied).Should().BeTrue();
            await PortUtils.IsValidPort(port).Should().BeTrue();
            await PortUtils.IsPortInUse(port).Should().BeFalse();
            AssertTcpAndUdpBindable(port);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task GetFreePort_WhenDefaultIsUdpOccupied_ReturnsAnotherFreePort()
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var occupied = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        try
        {
            var port = PortUtils.GetFreePort(occupied);
            await (port != occupied).Should().BeTrue();
            await PortUtils.IsValidPort(port).Should().BeTrue();
            await PortUtils.IsPortInUse(port).Should().BeFalse();
            AssertTcpAndUdpBindable(port);
        }
        finally
        {
            udp.Dispose();
        }
    }

    [Test]
    public async Task GetFreePort_WhenDefaultIsFree_KeepsIt()
    {
        var expected = AllocateAndReleaseLoopbackPort();
        var port = Utils.GetFreePort(expected);
        await port.Should().BeEqualTo(expected);
    }

    [Test]
    public async Task GetFreePort_ForZero_ReturnsUsablePort()
    {
        var port = PortUtils.GetFreePort(0);
        await PortUtils.IsValidPort(port).Should().BeTrue();
        await PortUtils.IsPortInUse(port).Should().BeFalse();
        AssertTcpAndUdpBindable(port);
    }

    private static async Task<bool> IsPortFreeAsync(int port, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (!PortUtils.IsPortInUse(port))
            {
                return true;
            }
            await Task.Delay(50);
        }
        return !PortUtils.IsPortInUse(port);
    }

    private static int AllocateAndReleaseLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void AssertTcpAndUdpBindable(int port)
    {
        var tcp = new TcpListener(IPAddress.Loopback, port);
        tcp.Start();
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        }
        finally
        {
            tcp.Stop();
        }
    }
}
