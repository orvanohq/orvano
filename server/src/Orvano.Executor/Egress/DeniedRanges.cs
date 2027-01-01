using System.Net;
using Orvano.Wire.Network;

namespace Orvano.Executor.Egress;

/// <summary>
/// The addresses the egress proxy never connects to (spec 0053, Egress denied ranges): every <see cref="SpecialAddresses"/>
/// range. <c>AllowPrivate</c> lifts the private range rule for the operator's own networks, but never for the always denied
/// set: loopback, unspecified, link local and cloud metadata addresses, the subnet pool, every subnet of the executor's own
/// interfaces and the socket proxy's addresses.
/// </summary>
internal sealed class DeniedRanges(IReadOnlyList<IPNetwork> allowPrivate, Func<IReadOnlyList<IPNetwork>> alwaysDenied)
{
    /// <summary>Whether the proxy must refuse <paramref name="address"/>.</summary>
    public bool IsDenied(IPAddress address)
    {
        var a = SpecialAddresses.Embedded(address);
        if (SpecialAddresses.IsHostLocal(a) || SpecialAddresses.IsMetadata(a) || alwaysDenied().Any(n => Same(n, a) && n.Contains(a)))
        {
            return true;
        }

        return SpecialAddresses.IsSpecial(a) && !allowPrivate.Any(n => Same(n, a) && n.Contains(a));
    }

    private static bool Same(IPNetwork n, IPAddress a) => n.BaseAddress.AddressFamily == a.AddressFamily;
}
