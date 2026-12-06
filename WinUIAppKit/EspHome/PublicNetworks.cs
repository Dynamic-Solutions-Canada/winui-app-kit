using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WinUIAppKit.EspHome;

/// <summary>A network Windows treats as Public, which the package's firewall rule does not open to Home Assistant.</summary>
/// <param name="Name">The network's name as Windows shows it, for example "Home Wi-Fi" or "Network 2".</param>
/// <param name="IsWireless">True for Wi-Fi, so the fix opens the Wi-Fi settings rather than Ethernet's.</param>
public sealed record PublicNetwork(string Name, bool IsWireless)
{
    /// <summary>The Windows Settings page where this network can be made Private.</summary>
    public Uri SettingsPage => new(IsWireless ? "ms-settings:network-wifi" : "ms-settings:network-ethernet");
}

/// <summary>
/// Finds the networks Home Assistant could reach this PC through that Windows treats as Public. The package's firewall
/// rule allows the ESPHome port on Private and Domain networks only, so on a Public one Home Assistant may discover the
/// PC but can't connect. Asks Windows' Network List Manager, which needs no administrator rights.
/// </summary>
public static class PublicNetworks
{
    static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    const int CategoryPublic = 0;

    /// <summary>
    /// The Public networks behind the interfaces the PC is advertised on (<see cref="NetInterface.Advertisable"/>), one
    /// per network. Empty when there are none, or when Windows can't say (logged), so a failure never shows a false
    /// warning. Blocking COM calls; call it off the UI thread.
    /// </summary>
    public static IReadOnlyList<PublicNetwork> Find()
    {
        var adapters = NetInterface.Advertisable().ToDictionary(n => n.AdapterId);
        var result = new List<PublicNetwork>();
        try
        {
            var manager = (INetworkListManager)new NetworkListManager();
            var connections = manager.GetNetworkConnections();
            while (connections.Next(1, out var connection, out uint fetched) == 0 && fetched == 1)
            {
                if (!adapters.TryGetValue(connection.GetAdapterId(), out var nic))
                {
                    continue;
                }

                var network = connection.GetNetwork();
                if (network.GetCategory() != CategoryPublic)
                {
                    continue;
                }

                string name = network.GetName();
                if (!result.Any(r => r.Name == name))
                {
                    result.Add(new PublicNetwork(name, nic.Type == NetworkInterfaceType.Wireless80211));
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Logger.Warn("Couldn't check which networks are public: {Reason}", ex.Message);
            return [];
        }

        return result;
    }

    // Network List Manager (netlistmgr.idl). The interfaces are dual, so InterfaceIsDual keeps IDispatch's slots in
    // front; methods are in vtable order, declared up to the last one used.

    [ComImport, Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    class NetworkListManager { }

    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkListManager
    {
        object GetNetworks(int flags);
        INetwork GetNetwork(Guid networkId);
        IEnumNetworkConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IEnumNetworkConnections
    {
        object NewEnum();
        [PreserveSig] int Next(uint count, out INetworkConnection connection, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkConnection
    {
        INetwork GetNetwork();
        short IsConnectedToInternet();
        short IsConnected();
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName([MarshalAs(UnmanagedType.BStr)] string name);
        [return: MarshalAs(UnmanagedType.BStr)] string GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);
        Guid GetNetworkId();
        int GetDomainType();
        IEnumNetworkConnections GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint lowCreated, out uint highCreated, out uint lowConnected, out uint highConnected);
        short IsConnectedToInternet();
        short IsConnected();
        int GetConnectivity();
        int GetCategory();
    }
}
