using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ferry.Core.Net;

internal static class NetworkInfo
{
    public static IPEndPoint Normalize(IPEndPoint endPoint) =>
        endPoint.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(endPoint.Address.MapToIPv4(), endPoint.Port) : endPoint;

    /// <summary>
    /// IPv4 addresses of this machine, most useful first: the real LAN (Ethernet or Wi-Fi with a
    /// gateway), then host-only and virtual-switch adapters (how VMs usually reach the host),
    /// then VPNs and anything else, which other PCs generally can't reach.
    /// </summary>
    public static IReadOnlyList<IPAddress> GetLocalAddresses()
    {
        var ranked = new List<(int Rank, IPAddress Address)>();
        foreach (var (networkInterface, properties, hasGateway) in UsableInterfacesWithDetails())
        {
            var physical = networkInterface.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx;
            var rank = physical ? (hasGateway ? 0 : 1) : 2;
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IsLinkLocal(unicast.Address)) continue;
                ranked.Add((rank, unicast.Address));
            }
        }

        return ranked.OrderBy(r => r.Rank).Select(r => r.Address).Distinct().ToList();
    }

    /// <summary>Each local IPv4 address with its subnet's directed broadcast address.</summary>
    public static IReadOnlyList<(IPAddress Local, IPAddress Broadcast)> GetBroadcastTargets()
    {
        var targets = new List<(IPAddress, IPAddress)>();
        foreach (var (properties, _) in UsableInterfaces())
        {
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var mask = unicast.IPv4Mask;
                if (mask is null || mask.Equals(IPAddress.Any)) continue;

                var address = unicast.Address.GetAddressBytes();
                var maskBytes = mask.GetAddressBytes();
                var broadcast = new byte[4];
                for (int i = 0; i < 4; i++) broadcast[i] = (byte)(address[i] | ~maskBytes[i]);
                targets.Add((unicast.Address, new IPAddress(broadcast)));
            }
        }

        return targets;
    }

    public static IReadOnlyList<IPAddress> GetDefaultGateways()
    {
        var gateways = new List<IPAddress>();
        foreach (var (properties, _) in UsableInterfaces())
        {
            foreach (var gateway in properties.GatewayAddresses)
            {
                var address = gateway.Address;
                if (address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any) && !gateways.Contains(address))
                    gateways.Add(address);
            }
        }

        return gateways;
    }

    static IEnumerable<(IPInterfaceProperties Properties, bool HasGateway)> UsableInterfaces() =>
        UsableInterfacesWithDetails().Select(i => (i.Properties, i.HasGateway));

    static IEnumerable<(NetworkInterface Interface, IPInterfaceProperties Properties, bool HasGateway)> UsableInterfacesWithDetails()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }

        foreach (var networkInterface in interfaces)
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up) continue;
            if (networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties properties;
            try
            {
                properties = networkInterface.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var hasGateway = properties.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            yield return (networkInterface, properties, hasGateway);
        }
    }

    static bool IsLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
