using System.Net;
using System.Net.Sockets;

namespace Orvano.Executor.Egress;

/// <summary>
/// The addresses the egress proxy never connects to (spec 0053, Egress denied ranges). <c>AllowPrivate</c> lifts the
/// private range rule for the operator's own networks, but never for the always denied set: loopback, the subnet pool,
/// every subnet of the executor's own interfaces and the socket proxy's addresses.
/// </summary>
internal sealed class DeniedRanges(IReadOnlyList<IPNetwork> allowPrivate, Func<IReadOnlyList<IPNetwork>> alwaysDenied)
{
    private static readonly IPNetwork[] V4 =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24",
            "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
            "224.0.0.0/4", "240.0.0.0/4",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork[] V6 =
    [
        .. new[]
        {
            "::/96", "64:ff9b:1::/48", "100::/64", "2001::/32", "2001:db8::/32", "2002::/16", "fc00::/7", "fe80::/10",
            "fec0::/10", "ff00::/8",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork[] Loopback = [IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("::1/128")];
    private static readonly IPNetwork Mapped = IPNetwork.Parse("::ffff:0:0/96");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");

    /// <summary>Whether the proxy must refuse <paramref name="address"/>.</summary>
    public bool IsDenied(IPAddress address)
    {
        var a = Embedded(address);
        if (Loopback.Any(n => n.Contains(a)) || alwaysDenied().Any(n => Same(n, a) && n.Contains(a)))
        {
            return true;
        }

        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            return V4.Any(n => n.Contains(a)) && !allowPrivate.Any(n => Same(n, a) && n.Contains(a));
        }

        var denied = !GlobalUnicast.Contains(a) || V6.Any(n => n.Contains(a));
        return denied && !allowPrivate.Any(n => Same(n, a) && n.Contains(a));
    }

    /// <summary>An IPv4 mapped or NAT64 address is checked as the IPv4 address inside it.</summary>
    public static IPAddress Embedded(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        if (address.IsIPv4MappedToIPv6 || Mapped.Contains(address) || Nat64.Contains(address))
        {
            var bytes = address.GetAddressBytes();
            return new IPAddress(bytes.AsSpan(12, 4));
        }

        return address;
    }

    private static bool Same(IPNetwork n, IPAddress a) => n.BaseAddress.AddressFamily == a.AddressFamily;
}
