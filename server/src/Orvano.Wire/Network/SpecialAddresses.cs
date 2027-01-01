using System.Net;
using System.Net.Sockets;

namespace Orvano.Wire.Network;

/// <summary>
/// The one list of addresses that are no public host: the special purpose ranges and the clouds' metadata services. Shared
/// by <c>orvano</c>'s outbound guard (spec 0057, AC-13) and the executor's egress proxy (spec 0053, Egress denied ranges).
/// Every check takes the address <see cref="Embedded"/> answers.
/// </summary>
public static class SpecialAddresses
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
            "::/96", "64:ff9b:1::/48", "100::/64", "2001::/23", "2001:db8::/32", "2002::/16",
            "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8", "3fff::/20",
        }.Select(IPNetwork.Parse),
    ];

    // The allocations inside 2001::/23 (IETF protocol assignments) that IANA's IPv6 special purpose address registry marks
    // globally reachable, as it stood on 2027-01-01: the port control, TURN and DNS-SD registration anycast addresses, AMT,
    // AS112, ORCHIDv2 and drone remote IDs. The rest of the block is not.
    private static readonly IPNetwork[] V6Reachable =
    [
        .. new[]
        {
            "2001:1::1/128", "2001:1::2/128", "2001:1::3/128", "2001:3::/32", "2001:4:112::/48", "2001:20::/28", "2001:30::/28",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork[] Host =
    [
        .. new[] { "0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "::/128", "::1/128", "fe80::/10" }.Select(IPNetwork.Parse),
    ];

    // AWS, Azure, GCP and Oracle on 169.254.169.254; AWS ECS tasks and EKS pods; AWS IPv6; GCP IPv6; Alibaba.
    private static readonly IPAddress[] Metadata =
    [
        IPAddress.Parse("169.254.169.254"), IPAddress.Parse("169.254.170.2"), IPAddress.Parse("169.254.170.23"),
        IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd00:ec2::23"), IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("100.100.100.200"),
    ];

    private static readonly IPNetwork Mapped = IPNetwork.Parse("::ffff:0:0/96");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");

    /// <summary>
    /// Whether <paramref name="address"/> is anything but a public unicast address: an IPv4 special purpose range, an IPv6
    /// address outside global unicast or a special range inside it, or no IP address at all.
    /// </summary>
    public static bool IsSpecial(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => V4.Any(n => n.Contains(address)),
            AddressFamily.InterNetworkV6 => !GlobalUnicast.Contains(address)
                || (V6.Any(n => n.Contains(address)) && !V6Reachable.Any(n => n.Contains(address))),
            _ => true,
        };
    }

    /// <summary>Whether <paramref name="address"/> is a cloud's metadata or credential service.</summary>
    public static bool IsMetadata(IPAddress address) => Metadata.Contains(address);

    /// <summary>Whether <paramref name="address"/> means this machine or its own link: loopback, unspecified or link local.</summary>
    public static bool IsHostLocal(IPAddress address) => Host.Any(n => n.BaseAddress.AddressFamily == address.AddressFamily && n.Contains(address));

    /// <summary>
    /// An IPv4 mapped (<c>::ffff:a.b.c.d</c>) or NAT64 (<c>64:ff9b::a.b.c.d</c>) address as the IPv4 address inside it;
    /// any other address as it is, with its scope ID dropped.
    /// </summary>
    public static IPAddress Embedded(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        if (address.IsIPv4MappedToIPv6 || Mapped.Contains(address) || Nat64.Contains(address))
        {
            return new IPAddress(bytes.AsSpan(12, 4));
        }

        return address.ScopeId == 0 ? address : new IPAddress(bytes);
    }
}
