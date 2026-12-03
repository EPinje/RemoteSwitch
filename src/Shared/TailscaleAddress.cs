using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RemoteSwitch.Shared;

/// <summary>Finds this machine's Tailscale IPv4 address (100.64.0.0/10 on the Tailscale adapter).</summary>
public static class TailscaleAddress
{
    public static IPAddress? Find()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;

            var looksLikeTailscale =
                nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeTailscale) continue;

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsCgnat(ua.Address))
                    return ua.Address;
            }
        }
        return null;
    }

    /// <summary>True for 100.64.0.0/10, the range Tailscale assigns from.</summary>
    public static bool IsCgnat(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64;
    }
}
