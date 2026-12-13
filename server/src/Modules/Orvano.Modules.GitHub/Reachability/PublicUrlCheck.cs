using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Modules.GitHub.Reachability;

/// <summary>What the public URL check found (spec 0066, AC-12).</summary>
/// <param name="Result"><c>unreachable</c>, <c>unlikely</c>, <c>unknown</c> or <c>likely</c>.</param>
/// <param name="Reason">Why, in words.</param>
internal sealed record PublicUrlVerdict(string Result, string Reason)
{
    public const string Unreachable = "unreachable";
    public const string Unlikely = "unlikely";
    public const string Unknown = "unknown";
    public const string Likely = "likely";
}

/// <summary>
/// Judges whether GitHub could reach <c>Api:PublicUrl</c> (spec 0066, AC-12): <c>unreachable</c> for a loopback or other
/// address the strict outbound rule denies, <c>localhost</c> or a local name suffix; <c>unlikely</c> when the name
/// resolves (within 2 seconds) to any denied address; <c>unknown</c> when it does not resolve; <c>likely</c> otherwise.
/// </summary>
internal sealed class PublicUrlCheck(IOptions<PublicUrlOptions> publicUrl, IOutboundDns dns)
{
    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".internal", ".home.arpa", ".localdomain"];

    public async Task<PublicUrlVerdict> CheckAsync(CancellationToken cancellationToken)
    {
        if (!PublicUrl.TryNormalize(publicUrl.Value.PublicUrl, out var origin, out _) || !Uri.TryCreate(origin, UriKind.Absolute, out var url))
        {
            return new PublicUrlVerdict(PublicUrlVerdict.Unreachable, "Api:PublicUrl is not set to a valid URL.");
        }

        var host = url.Host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(host, out var literal))
        {
            return OutboundAddressRule.Strict.IsAllowed(literal)
                ? new PublicUrlVerdict(PublicUrlVerdict.Likely, $"{host} is a public address.")
                : new PublicUrlVerdict(PublicUrlVerdict.Unreachable, $"{host} is a loopback or private address, which GitHub cannot reach.");
        }

        if (host == "localhost" || LocalSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)))
        {
            return new PublicUrlVerdict(PublicUrlVerdict.Unreachable, $"{host} is a local name, which GitHub cannot reach.");
        }

        IPAddress[] addresses;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            addresses = await dns.ResolveAsync(host, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new PublicUrlVerdict(PublicUrlVerdict.Unknown, $"{host} did not resolve from this server, so whether GitHub can reach it is unknown.");
        }

        if (addresses.Length == 0)
        {
            return new PublicUrlVerdict(PublicUrlVerdict.Unknown, $"{host} did not resolve from this server, so whether GitHub can reach it is unknown.");
        }

        return addresses.Any(a => !OutboundAddressRule.Strict.IsAllowed(a))
            ? new PublicUrlVerdict(PublicUrlVerdict.Unlikely, $"{host} resolves to a private address here; GitHub reaches it only if public DNS points elsewhere.")
            : new PublicUrlVerdict(PublicUrlVerdict.Likely, $"{host} resolves to public addresses.");
    }
}
