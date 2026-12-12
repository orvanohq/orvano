using System.Net;

namespace Orvano.Infrastructure.Outbound;

/// <summary>
/// What <see cref="GuardedConnector"/> leaves on the request it connected (spec 0058, AC-7): the address it reached, so a
/// sender can tell an address the strict rule allows from one only an operator's allowed range lets through.
/// </summary>
public static class OutboundConnection
{
    /// <summary>The checked address the connection was made to; set only once the connect succeeded.</summary>
    public static HttpRequestOptionsKey<IPAddress> Address { get; } = new("orvano.outbound.address");
}
