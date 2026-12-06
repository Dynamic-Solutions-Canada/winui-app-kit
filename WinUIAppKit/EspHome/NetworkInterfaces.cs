// Adapted from windows-bt-proxy-for-ha (https://github.com/rubenwe/windows-bt-proxy-for-ha, MIT licence in
// WinUIAppKit/EspHome/LICENSE-windows-bt-proxy-for-ha.txt,
// Copyright (c) 2026 Ruben W.), Discovery/InterfaceSelector.cs.
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WinUIAppKit.EspHome;

/// <summary>
/// A network interface reduced to what mDNS advertising and the public network check need. <paramref name="AdapterId"/>
/// is the adapter's GUID, which Windows' Network List Manager uses to name it.
/// </summary>
internal sealed record NetInterface(int Index, Guid AdapterId, string Name, string Description, NetworkInterfaceType Type, IPAddress IPv4)
{
    /// <summary>
    /// Adapter names and descriptions that mark VPNs, WSL and virtual machine switches. Home Assistant is not on the
    /// other side of those, and advertising there would hand it an address it cannot reach.
    /// </summary>
    static readonly string[] VirtualMarkers =
    [
        "tailscale", "wireguard", "wintun", "hyper-v", "vethernet", "wsl", "vpn", "tap-", "zerotier", "virtualbox", "vmware",
    ];

    /// <summary>
    /// The interfaces to advertise on: up, with a usable IPv4 address (not 169.254.x.x), and not loopback, a tunnel
    /// or a known virtual adapter.
    /// </summary>
    public static IReadOnlyList<NetInterface> Advertisable()
    {
        var result = new List<NetInterface>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || VirtualMarkers.Any(m => nic.Name.Contains(m, StringComparison.OrdinalIgnoreCase)
                                        || nic.Description.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                var properties = nic.GetIPProperties();
                int index = properties.GetIPv4Properties()?.Index ?? 0;
                var address = properties.UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(a));
                if (index != 0 && address != null && Guid.TryParse(nic.Id, out var adapterId))
                {
                    result.Add(new NetInterface(index, adapterId, nic.Name, nic.Description, nic.NetworkInterfaceType, address));
                }
            }
            catch (NetworkInformationException)
            {
                // IPv4 is off on this interface, or it just went away.
            }
        }

        return result;
    }

    static bool IsLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
