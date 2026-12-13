using System.Net.NetworkInformation;

namespace ServiceLib.Common;

/// <summary>
/// Cheap cross-platform check that the Mihomo TUN/Wintun adapter is actually up.
/// Process liveness alone does not prove that the tunnel was created.
/// </summary>
public static class TunInterfaceProbe
{
    public static bool IsUp(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                nic.OperationalStatus == OperationalStatus.Up &&
                (string.Equals(nic.Name, deviceName, StringComparison.OrdinalIgnoreCase) ||
                 (nic.Description?.Contains(deviceName, StringComparison.OrdinalIgnoreCase) ?? false)));
        }
        catch
        {
            // The probe is advisory: never turn a permissions/API hiccup into a crash.
            return false;
        }
    }
}
