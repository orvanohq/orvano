using System.Net;

namespace Orvano.Infrastructure.Outbound;

/// <summary>The one name lookup the outbound guard makes per connect (spec 0057, AC-13). Tests replace it to play rebinding.</summary>
public interface IOutboundDns
{
    /// <summary>Every address <paramref name="host"/> resolves to.</summary>
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>The system resolver. It may read <c>/etc/hosts</c> and search domains, which is safe: the guard checks the answer.</summary>
public sealed class SystemOutboundDns : IOutboundDns
{
    /// <summary>The lookup itself, a seam for the tests.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } = Dns.GetHostAddressesAsync;

    // On Linux a lookup that has started does not look at its token, so the wait does.
    /// <inheritdoc />
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Lookup(host, cancellationToken).WaitAsync(cancellationToken);
}
