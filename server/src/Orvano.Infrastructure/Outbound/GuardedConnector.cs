using System.Net;
using System.Net.Sockets;

namespace Orvano.Infrastructure.Outbound;

/// <summary>
/// The connect step of every outbound request to a URL a tenant chose (spec 0057, AC-13, AC-14): a
/// <see cref="SocketsHttpHandler.ConnectCallback"/> that resolves the host once, refuses the whole request when there
/// is no address, too many, or any address the rule denies, and then connects only to the addresses it checked. No
/// second lookup happens, so a DNS answer that changes between check and connect cannot reach a denied address. The
/// server's own public addresses are denied too (spec 0101, AC-3).
/// </summary>
/// <param name="rule">Which addresses are allowed.</param>
/// <param name="dns">The resolver.</param>
/// <param name="own">The server's own addresses; <see langword="null"/> only where the rule lifts every range (a local stub).</param>
public sealed class GuardedConnector(OutboundAddressRule rule, IOutboundDns dns, OwnAddresses? own)
{
    /// <summary>The most addresses one host may resolve to.</summary>
    public const int MaxAddresses = 16;

    /// <summary>Plug into <see cref="SocketsHttpHandler.ConnectCallback"/>.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var endpoint = context.DnsEndPoint;
        var addresses = await ResolveAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken).ConfigureAwait(false);
                context.InitialRequestMessage.Options.Set(OutboundConnection.Address, address);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    /// <summary>The checked addresses of <paramref name="host"/>, in the resolver's order, or a refusal.</summary>
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        var literal = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(literal, out var parsed))
        {
            addresses = [parsed];
        }
        else
        {
            try
            {
                addresses = await dns.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException exception)
            {
                throw new OutboundRefusedException(OutboundRefusal.DnsFailed, $"The host {host} did not resolve.", exception);
            }
        }

        if (addresses.Length == 0)
        {
            throw new OutboundRefusedException(OutboundRefusal.AddressNotAllowed, $"The host {host} resolved to no address.");
        }

        if (addresses.Length > MaxAddresses)
        {
            throw new OutboundRefusedException(OutboundRefusal.AddressNotAllowed, $"The host {host} resolved to more than {MaxAddresses} addresses.");
        }

        IReadOnlySet<IPAddress>? ownNow = null;
        if (own is not null && (ownNow = await own.CurrentAsync(cancellationToken).ConfigureAwait(false)) is null)
        {
            throw new OutboundRefusedException(OutboundRefusal.DnsFailed, "This server's own addresses are not known yet, so nothing can be checked against them.");
        }

        if (addresses.Any(a => (a.AddressFamily == AddressFamily.InterNetworkV6 && a.ScopeId != 0) || !rule.IsAllowed(a, ownNow)))
        {
            throw new OutboundRefusedException(OutboundRefusal.AddressNotAllowed, $"The host {host} resolves to an address that is not allowed.");
        }

        // Connect to the address as checked: a mapped or NAT64 form keeps its own bytes, which the rule judged by the IPv4 inside.
        return addresses;
    }
}
