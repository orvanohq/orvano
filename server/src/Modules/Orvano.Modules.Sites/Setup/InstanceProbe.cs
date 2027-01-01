using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.Sites.Setup;

/// <summary>Where one probe goes: an address, the port, and the name sent as SNI and <c>Host</c> (an IP literal sends no SNI).</summary>
internal sealed record ProbeTarget(IPAddress Address, int Port, string Host);

/// <summary>What the probe's TLS handshake showed (spec 0091, AC-8).</summary>
/// <param name="Errors">The policy errors the system's trust found: none for a chain to a system root with a matching, valid name.</param>
/// <param name="TimeInvalid">The chain said the certificate is outside its validity.</param>
/// <param name="IssuerOrganization">The leaf's issuer <c>O=</c>, or null.</param>
/// <param name="IssuerName">The leaf's issuer common name, or null.</param>
/// <param name="NotAfter">The leaf's expiry, in UTC; null when no certificate was sent.</param>
internal sealed record ProbeCertificate(SslPolicyErrors Errors, bool TimeInvalid, string? IssuerOrganization, string? IssuerName, DateTimeOffset? NotAfter);

/// <summary>One probe's exchange: whether an HTTP answer came, its body (at most 256 bytes) and the certificate seen.</summary>
internal sealed record ProbeExchange(bool Answered, string? Body, ProbeCertificate? Certificate)
{
    public static ProbeExchange NotReached { get; } = new(false, null, null);
}

/// <summary>The socket and TLS part of the probe, a seam so tests can route an address into the test host.</summary>
internal interface IProbeTransport
{
    /// <summary>Sends <c>GET <paramref name="path"/></c> over HTTPS to the target. Throws when nothing answered.</summary>
    Task<ProbeExchange> GetAsync(ProbeTarget target, string path, CancellationToken cancellationToken);
}

/// <summary>How one address came out (spec 0091, AC-7).</summary>
internal enum ProbeVerdict
{
    /// <summary>It answered this instance's keyed hash of the run's nonce.</summary>
    Reached,

    /// <summary>It answered over HTTP, but not with the expected value: another server.</summary>
    Other,

    /// <summary>Refused, reset, timed out, a TLS failure before any answer, or an address never probed.</summary>
    NotReached,

    /// <summary>A loopback address, never probed.</summary>
    Loopback,
}

/// <summary>One address's verdict and, for a reached address, the certificate it showed.</summary>
internal sealed record ProbeResult(IPAddress Address, ProbeVerdict Verdict, ProbeCertificate? Certificate);

/// <summary>
/// Asks this instance, at an address the operator's own DNS gave for the operator's own name in the same run, for a value
/// only it can compute (spec 0091, AC-7 and AC-10): <c>GET /setup/probe/&lt;nonce&gt;</c> over HTTPS. It never probes a
/// loopback, unspecified, multicast or link local address, sends nothing secret, gives each address 5 seconds, and logs
/// nothing. With <c>DomainDns</c> it is the only code in the Sites module that opens a socket (<c>DomainDnsAllowListTests</c>).
/// </summary>
internal sealed class InstanceProbe(IProbeTransport transport)
{
    /// <summary>Tests only: probe a loopback address too, so the real transport can be tried against a local listener.</summary>
    internal bool ProbeLoopbackForTests { get; init; }

    /// <summary>The most time one address may take.</summary>
    public static readonly TimeSpan PerAddress = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether an address may be probed, is loopback, or is never probed: unspecified, multicast, link local, broadcast or
    /// a cloud metadata address (AWS IPv6 <c>fd00:ec2::254</c>, Alibaba <c>100.100.100.200</c>). An IPv4 address carried
    /// inside IPv6 (mapped, NAT64 <c>64:ff9b::/96</c>, 6to4 <c>2002::/16</c> or IPv4 compatible <c>::a.b.c.d</c>) is
    /// judged as the IPv4 address inside it. Other private addresses are probed: they are the operator's own DNS answer.
    /// </summary>
    public static ProbeVerdict? Screen(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        address = EmbeddedV4(address);
        if (IPAddress.IsLoopback(address))
        {
            return ProbeVerdict.Loopback;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var never = bytes[0] == 0 || bytes[0] >= 224 || (bytes[0] == 169 && bytes[1] == 254) || address.Equals(AlibabaMetadata);
            return never ? ProbeVerdict.NotReached : null;
        }

        return address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast || address.IsIPv6LinkLocal || address.Equals(AwsMetadataV6)
            ? ProbeVerdict.NotReached
            : null;
    }

    private static readonly IPAddress AlibabaMetadata = IPAddress.Parse("100.100.100.200");
    private static readonly IPAddress AwsMetadataV6 = IPAddress.Parse("fd00:ec2::254");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork Compatible = IPNetwork.Parse("::/96");

    /// <summary>The IPv4 address an IPv6 address carries (mapped, NAT64, 6to4 or IPv4 compatible), else the address itself.</summary>
    internal static IPAddress EmbeddedV4(IPAddress address)
    {
        var embedded = OutboundAddressRule.Embedded(address);
        if (embedded.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return embedded;
        }

        var bytes = embedded.GetAddressBytes();
        if (SixToFour.Contains(embedded))
        {
            return new IPAddress(bytes.AsSpan(2, 4));
        }

        // ::/96 holds :: and ::1 too, which stay IPv6 (unspecified and loopback).
        return Compatible.Contains(embedded) && !embedded.Equals(IPAddress.IPv6Any) && !embedded.Equals(IPAddress.IPv6Loopback)
            ? new IPAddress(bytes.AsSpan(12, 4))
            : embedded;
    }

    /// <summary>Probes one address, after <see cref="Screen"/>, for the run's nonce; every failure is <see cref="ProbeVerdict.NotReached"/>.</summary>
    public async Task<ProbeResult> ProbeAsync(ProbeTarget target, string nonce, string expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (Screen(target.Address) is { } screened && !(ProbeLoopbackForTests && screened == ProbeVerdict.Loopback))
        {
            return new ProbeResult(target.Address, screened, null);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PerAddress);
        ProbeExchange exchange;
        try
        {
            exchange = await transport.GetAsync(target, SetupProbe.PathOf(nonce), limit.Token).WaitAsync(PerAddress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new ProbeResult(target.Address, ProbeVerdict.NotReached, null);
        }

        if (!exchange.Answered)
        {
            return new ProbeResult(target.Address, ProbeVerdict.NotReached, null);
        }

        var body = exchange.Body?.Trim() ?? "";
        var matched = body.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(body), Encoding.ASCII.GetBytes(expected));
        return matched
            ? new ProbeResult(target.Address, ProbeVerdict.Reached, exchange.Certificate)
            : new ProbeResult(target.Address, ProbeVerdict.Other, null);
    }
}

/// <summary>
/// The product transport: one HTTP/1.1 request on a connection to the given address only, with no proxy, no redirect, no
/// cookie, no credential and no trace header; a 3 second connect limit; a certificate callback that accepts every
/// certificate so the answer can still be read, and records what the system's trust thought of it; at most 256 bytes read.
/// </summary>
internal sealed class HttpProbeTransport : IProbeTransport
{
    public const int MaxBodyBytes = 256;

    /// <summary>Tests only: roots to trust instead of the system's, so a test certificate can be judged trusted.</summary>
    internal X509Certificate2Collection? TrustRootsForTests { get; init; }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    public async Task<ProbeExchange> GetAsync(ProbeTarget target, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ProbeCertificate? certificate = null;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            ConnectTimeout = ConnectTimeout,
            ActivityHeadersPropagator = null,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(target.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(target.Address, target.Port), token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = TrustRootsForTests is { } roots ? TestChainPolicy(roots) : OutboundTls.ChainPolicy(),
#pragma warning disable CA5359 // Spec 0091, AC-8: the answer must still be read; the trust verdict is recorded, never skipped. Nothing secret is sent.
                RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                {
                    certificate = Read(cert, chain, errors);
                    return true;
                },
#pragma warning restore CA5359
            },
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var host = target.Host.Contains(':', StringComparison.Ordinal) ? $"[{target.Host}]" : target.Host;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://{host}:{target.Port}{path}"))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Orvano-Setup-Check", "1"));
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[MaxBodyBytes];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                length += read;
            }

            return new ProbeExchange(true, Encoding.ASCII.GetString(buffer, 0, length), certificate);
        }
    }

    private static X509ChainPolicy TestChainPolicy(X509Certificate2Collection roots)
    {
        var policy = OutboundTls.ChainPolicy();
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.AddRange(roots);
        return policy;
    }

    /// <summary>Copies what the handshake showed out of the callback's objects, which are not ours to keep.</summary>
    internal static ProbeCertificate Read(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            return new ProbeCertificate(errors | SslPolicyErrors.RemoteCertificateNotAvailable, false, null, null, null);
        }

        using var leaf = new X509Certificate2(certificate);
        var timeInvalid = chain?.ChainStatus.Any(status => status.Status.HasFlag(X509ChainStatusFlags.NotTimeValid)) == true;
        // A part of the name may hold several values, which has no single type to read: it is passed over.
        var organization = leaf.IssuerName.EnumerateRelativeDistinguishedNames()
            .Where(name => !name.HasMultipleElements && name.GetSingleElementType().Value == "2.5.4.10")
            .Select(name => name.GetSingleElementValue())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var issuer = leaf.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        return new ProbeCertificate(errors, timeInvalid, organization, string.IsNullOrWhiteSpace(issuer) ? null : issuer,
            new DateTimeOffset(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero));
    }
}
