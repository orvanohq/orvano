using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// The IPv4 pool project networks come from (spec 0053, AC-3): <c>Executor:Sandbox:SubnetPool</c>, cut into blocks of
/// <c>Executor:Sandbox:SubnetPrefix</c>. Pure arithmetic; <see cref="ProjectNetworks"/> asks Docker which blocks are taken.
/// </summary>
internal sealed class SubnetPool
{
    private SubnetPool(IPNetwork network) => Network = network;

    public IPNetwork Network { get; }

    public int PrefixLength => Network.PrefixLength;

    public static bool TryParse(string? text, out SubnetPool? pool)
    {
        pool = null;
        if (!IPNetwork.TryParse(text, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork
            || network.PrefixLength is < 8 or > 28 || network.ToString() != text)
        {
            return false;
        }

        pool = new SubnetPool(network);
        return true;
    }

    public static SubnetPool Parse(string text) =>
        TryParse(text, out var pool) ? pool! : throw new FormatException($"Not an IPv4 pool: {text}");

    public bool Contains(IPAddress address) => Network.Contains(Normalize(address));

    public bool Overlaps(IPNetwork other) => Overlap(Network, other);

    /// <summary>The first block of <paramref name="prefix"/> bits that overlaps none of <paramref name="taken"/>, or null.</summary>
    public IPNetwork? FirstFree(int prefix, IEnumerable<IPNetwork> taken)
    {
        var used = taken.Where(t => t.BaseAddress.AddressFamily == AddressFamily.InterNetwork).ToList();
        var start = ToUInt(Network.BaseAddress);
        var step = 1u << (32 - prefix);
        var count = 1L << (prefix - Network.PrefixLength);
        for (long i = 0; i < count; i++)
        {
            var candidate = new IPNetwork(FromUInt(start + (uint)(i * step)), prefix);
            if (!used.Any(u => Overlap(u, candidate)))
            {
                return candidate;
            }
        }

        return null;
    }

    public static bool Overlap(IPNetwork a, IPNetwork b) =>
        a.BaseAddress.AddressFamily == b.BaseAddress.AddressFamily && (a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress));

    /// <summary>The address <paramref name="offset"/> places after the network address (1 is the first host).</summary>
    public static IPAddress HostAt(IPNetwork network, int offset) => FromUInt(ToUInt(network.BaseAddress) + (uint)offset);

    /// <summary>The offset of <paramref name="address"/> inside <paramref name="network"/>.</summary>
    public static int OffsetOf(IPNetwork network, IPAddress address) => (int)(ToUInt(Normalize(address)) - ToUInt(network.BaseAddress));

    /// <summary>How many addresses a network of this prefix holds, the network and broadcast addresses included.</summary>
    public static int Size(int prefix) => 1 << (32 - prefix);

    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static uint ToUInt(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(Normalize(address).GetAddressBytes());

    public static IPAddress FromUInt(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
}
