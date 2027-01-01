using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Orvano.Infrastructure.Outbound;

/// <summary>
/// Which addresses an outbound request to a URL a tenant chose may reach (spec 0057, AC-13): public unicast only. Every
/// IPv4 special purpose range and every IPv6 address outside global unicast (plus the special ranges inside it) is
/// denied; an IPv4 mapped or NAT64 address is checked as the IPv4 address inside it. The server's own interface
/// addresses are denied too. Only the operator's <c>allowRanges</c> lift a range or an own address, and nothing lifts
/// the cloud metadata addresses.
/// </summary>
public sealed class OutboundAddressRule
{
    private static readonly IPNetwork[] DeniedV4 =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24",
            "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
            "224.0.0.0/4", "240.0.0.0/4",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork[] DeniedV6 =
    [
        .. new[]
        {
            "::/96", "64:ff9b:1::/48", "100::/64", "2001::/32", "2001:2::/48", "2001:10::/28", "2001:db8::/32", "2002::/16", "fc00::/7", "fe80::/10",
            "fec0::/10", "ff00::/8", "3fff::/20",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork Mapped = IPNetwork.Parse("::ffff:0:0/96");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");

    // Ranges worth a startup warning when an operator allows them: loopback, link local (cloud metadata) and the
    // unspecified address.
    private static readonly IPNetwork[] Sensitive =
    [
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("::1/128"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("fd00:ec2::/32"),
        IPNetwork.Parse("fd20:ce::/32"),
    ];

    // Cloud metadata and credential services: refused whatever the operator allows (AWS, Azure, GCP, Oracle on
    // 169.254.169.254; AWS ECS tasks and EKS pods; AWS IPv6; GCP IPv6; Alibaba).
    private static readonly IPAddress[] Metadata =
    [
        IPAddress.Parse("169.254.169.254"), IPAddress.Parse("169.254.170.2"), IPAddress.Parse("169.254.170.23"),
        IPAddress.Parse("fd00:ec2::254"), IPAddress.Parse("fd00:ec2::23"), IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("100.100.100.200"),
    ];

    private readonly IPNetwork[] _allow;
    private readonly HashSet<IPAddress> _own;

    /// <summary>A rule that lifts only <paramref name="allowRanges"/> and also denies <paramref name="ownAddresses"/>.</summary>
    public OutboundAddressRule(IEnumerable<IPNetwork> allowRanges, IEnumerable<IPAddress>? ownAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(allowRanges);
        _allow = [.. allowRanges];
        _own = [.. (ownAddresses ?? []).Select(Embedded)];
    }

    /// <summary>The unicast addresses of this machine's network interfaces, read now (spec 0057, AC-13), or <see langword="null"/> when they cannot be read.</summary>
    public static IReadOnlyList<IPAddress>? LocalAddresses()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .Distinct()];
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>The rule with nothing lifted.</summary>
    public static OutboundAddressRule Strict { get; } = new([]);

    /// <summary>The ranges this rule lifts.</summary>
    public IReadOnlyList<IPNetwork> AllowRanges => _allow;

    /// <summary>Whether a request may connect to <paramref name="address"/>.</summary>
    public bool IsAllowed(IPAddress address) => IsAllowed(address, null);

    /// <summary>Whether a request may connect to <paramref name="address"/>, on a server whose own addresses are <paramref name="own"/> too.</summary>
    public bool IsAllowed(IPAddress address, IReadOnlySet<IPAddress>? own)
    {
        ArgumentNullException.ThrowIfNull(address);
        var a = Embedded(address);
        if (Metadata.Contains(a))
        {
            return false;
        }

        if (_allow.Any(n => SameFamily(n, a) && n.Contains(a)))
        {
            return true;
        }

        if (_own.Contains(a) || own?.Contains(a) == true)
        {
            return false;
        }

        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            return !DeniedV4.Any(n => n.Contains(a));
        }

        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return GlobalUnicast.Contains(a) && !DeniedV6.Any(n => n.Contains(a));
        }

        return false;
    }

    /// <summary>Whether any lifted range covers loopback, link local or unspecified addresses (startup warns).</summary>
    public IEnumerable<IPNetwork> SensitiveAllowances() =>
        _allow.Where(range => Sensitive.Any(s => SameFamily(s, range.BaseAddress) && (s.Contains(range.BaseAddress) || range.Contains(s.BaseAddress))));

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

    /// <summary>Parses one comma separated list of CIDR ranges (a setting), or throws <see cref="FormatException"/> naming the bad entry.</summary>
    public static IReadOnlyList<IPNetwork> ParseRanges(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var ranges = new List<IPNetwork>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPNetwork.TryParse(part, out var range))
            {
                throw new FormatException($"'{part}' is not a CIDR range such as 10.0.0.0/8 or fd00::/8.");
            }

            ranges.Add(range);
        }

        return ranges;
    }

    private static bool SameFamily(IPNetwork network, IPAddress address) => network.BaseAddress.AddressFamily == address.AddressFamily;
}
