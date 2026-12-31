using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Sites;

namespace Orvano.Modules.Sites.Setup;

/// <summary>
/// The <c>domain</c>, <c>https</c> and <c>sites_dns</c> setup checks (spec 0091, AC-5 to AC-10): the instance host and a
/// fresh name under the sites host are looked up through <see cref="IDomainDns"/>, then every address is asked, through
/// <see cref="InstanceProbe"/>, for this instance's keyed hash of the run's nonce, all under one 12 second deadline.
/// These are the operator's own names, never a tenant's, and nothing is ever sent under a site name. When the console has
/// an address of its own (spec 0105), <c>domain</c> and <c>https</c> cover that host too.
/// </summary>
internal sealed class HostSetupChecks(
    PublicUrl publicUrl,
    SiteAddresses sites,
    IOptions<SitesOptions> options,
    IDomainDns dns,
    InstanceProbe probe,
    IKeyedHash hash,
    TimeProvider time) : ISetupCheck
{
    /// <summary>The deadline of the whole source: DNS and every probe.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);

    /// <summary>The most addresses of one name that are judged.</summary>
    public const int MaxAddresses = 8;

    /// <summary>A trusted certificate expiring sooner than this is <c>expiring</c>: Caddy renews at 30 days left.</summary>
    public static readonly TimeSpan ExpiringWithin = TimeSpan.FromDays(14);

    private const string DockerIpv6Hint = " IPv6 is often off inside Docker.";

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.Domain, SetupCheckIds.Https, SetupCheckIds.SitesDns];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        var token = deadline.Token;

        var instance = new Uri(publicUrl.Origin);
        var host = instance.IdnHost.ToLowerInvariant();
        var port = instance.Port;
        var instanceLocal = instance.Scheme == Uri.UriSchemeHttp || IsLocal(host);
        var instanceIp = !instanceLocal && IPAddress.TryParse(host, out var literal) ? literal : null;

        var sitesBase = sites.Base;
        var sitesLocal = sitesBase is not null && (sitesBase.Scheme == Uri.UriSchemeHttp || IsLocal(sitesBase.Host));
        // A local instance host has no name to probe under, so a public sites host is not looked up either (instance_local).
        var sitesName = sitesBase is null || sitesLocal || instanceLocal ? null : $"orvano-check-{RandomNumberGenerator.GetHexString(16, lowercase: true)}.{sitesBase.Host}";

        // The console's own host, when it has one, is looked up and probed beside them, under its own name (spec 0105, AC-14).
        var consoleUrl = new Uri(publicUrl.ConsoleOrigin);
        var consoleCheck = instanceLocal || instanceIp is not null || publicUrl.ConsoleOrigin == publicUrl.Origin ? null : CheckConsoleAsync(consoleUrl, token);

        // Both names are looked up at once; the instance host only when it is a name to look up.
        var instanceLookup = instanceLocal || instanceIp is not null ? null : LookupAsync(host, token);
        var sitesLookup = sitesName is null ? null : LookupAsync(sitesName, token);
        var instanceDns = instanceLookup is null ? null : await instanceLookup.ConfigureAwait(false);
        var sitesDns = sitesLookup is null ? null : await sitesLookup.ConfigureAwait(false);

        IReadOnlyList<IPAddress> domainAddresses = instanceIp is not null ? [instanceIp] : instanceDns?.Addresses ?? [];
        IReadOnlyList<IPAddress> sitesAddresses = sitesDns?.Addresses ?? [];

        // One probe per address, all at the instance host's name: an address both names share is probed once (AC-9). A local
        // instance host has no name to probe at, so nothing is probed.
        var verdicts = new Dictionary<IPAddress, ProbeResult>();
        if (!instanceLocal)
        {
            var nonce = SetupProbe.NewNonce();
            var expected = SetupProbe.Answer(hash, nonce)!;
            var probeHost = instanceIp?.ToString() ?? host;
            var probed = await Task.WhenAll(domainAddresses.Concat(sitesAddresses).Distinct().Select(address =>
                probe.ProbeAsync(new ProbeTarget(address, port, probeHost), nonce, expected, token))).ConfigureAwait(false);
            verdicts = probed.ToDictionary(result => result.Address);
        }

        ProbeResult VerdictOf(IPAddress address) => verdicts.GetValueOrDefault(address) ?? new ProbeResult(address, ProbeVerdict.NotReached, null);

        var domainResults = domainAddresses.Select(VerdictOf).ToList();
        var routing = RoutingAddresses();
        var domain = instanceLocal ? Local(SetupCheckIds.Domain, $"{host} is a local address, so it needs no DNS record.")
            : instanceIp is not null ? SetupCheckResult.Attention(SetupCheckIds.Domain, "ip_address",
                $"Orvano is set up with the address {host}. Let's Encrypt gives no certificate for a bare address: set ORVANO_DOMAIN to a domain name that points here.")
            : JudgeDomain(host, port, instanceDns!, domainResults, routing);
        var https = instanceLocal ? Local(SetupCheckIds.Https, "A local install needs no public certificate.")
            : instanceIp is not null ? SetupCheckResult.Attention(SetupCheckIds.Https, "ip_address", "No public certificate names a bare address. Use a domain name to get HTTPS.")
            : JudgeHttps(host, domainResults, time.GetUtcNow());
        if (consoleCheck is not null)
        {
            var (consoleDomain, consoleHttps) = await consoleCheck.ConfigureAwait(false);
            var consoleHost = consoleUrl.IdnHost.ToLowerInvariant();
            domain = Both(domain, consoleDomain, $"{domain.Detail} {consoleDomain.Detail}");
            https = Both(https, consoleHttps, $"{host}: {https.Detail} {consoleHost}: {consoleHttps.Detail}");
        }

        var reached = domainResults.Where(result => result.Verdict == ProbeVerdict.Reached).Select(result => result.Address).ToList();
        var sitesCheck = sitesBase is null ? SetupCheckResult.Optional(SetupCheckIds.SitesDns, "sites_off", "Sites are off on this instance (no sites domain set).")
            : sitesLocal ? SetupCheckResult.Optional(SetupCheckIds.SitesDns, "local", $"{sitesBase.Host} is a local address, so it needs no DNS record.")
            : instanceLocal ? SetupCheckResult.Optional(SetupCheckIds.SitesDns, "instance_local",
                $"Orvano runs on the local address {host}, so it cannot check *.{sitesBase.Host} yet. Check again once Orvano has a public domain.")
            : JudgeSites(sitesBase.Host, sitesDns!, [.. sitesAddresses.Select(VerdictOf)], reached, routing, host);
        return [domain, https, sitesCheck];
    }

    /// <summary>
    /// One result for the API host and the console host (spec 0105, AC-14): the API host's problem first, then the
    /// console's, whose text names its host, else both passed with <paramref name="passed"/>.
    /// </summary>
    public static SetupCheckResult Both(SetupCheckResult api, SetupCheckResult console, string passed)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(console);
        return api.Status != SetupCheckStatus.Passed ? api
            : console.Status != SetupCheckStatus.Passed ? console
            : api with { Detail = passed };
    }

    private async Task<(SetupCheckResult Domain, SetupCheckResult Https)> CheckConsoleAsync(Uri console, CancellationToken cancellationToken)
    {
        var host = console.IdnHost.ToLowerInvariant();
        var lookup = IPAddress.TryParse(host, out var literal) ? new Lookup([literal], false, false) : await LookupAsync(host, cancellationToken).ConfigureAwait(false);
        var nonce = SetupProbe.NewNonce();
        var expected = SetupProbe.Answer(hash, nonce)!;
        var results = await Task.WhenAll(lookup.Addresses.Distinct().Select(address =>
            probe.ProbeAsync(new ProbeTarget(address, console.Port, host), nonce, expected, cancellationToken))).ConfigureAwait(false);
        return (JudgeDomain(host, console.Port, lookup, results, RoutingAddresses()), JudgeHttps(host, results, time.GetUtcNow()));
    }

    /// <summary>Whether a host is local (AC-5): localhost, a name under a local suffix, or a loopback address.</summary>
    public static bool IsLocal(string host)
    {
        var name = host.TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(name.Trim('[', ']'), out var address))
        {
            return IPAddress.IsLoopback(address);
        }

        return name == "localhost" || name.EndsWith(".localhost", StringComparison.Ordinal) || name.EndsWith(".local", StringComparison.Ordinal)
            || name.EndsWith(".internal", StringComparison.Ordinal) || name.EndsWith(".home.arpa", StringComparison.Ordinal)
            || name.EndsWith(".localdomain", StringComparison.Ordinal);
    }

    /// <summary>The <c>domain</c> verdict for a name (AC-6 and AC-7), from its lookup and its addresses' probes.</summary>
    public static SetupCheckResult JudgeDomain(string host, int port, Lookup lookup, IReadOnlyList<ProbeResult> results, IReadOnlyList<IPAddress> routing)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        const string Id = SetupCheckIds.Domain;
        if (lookup.Addresses.Count == 0)
        {
            if (lookup.BothMissing)
            {
                return routing.Count == 0
                    ? SetupCheckResult.Attention(Id, "no_records", $"{host} has no A or AAAA record. Add an A record for {host} that points to this server's public address.")
                    : SetupCheckResult.Attention(Id, "no_records", $"{host} has no A or AAAA record. Add the record below.", AddressRecords(host, routing));
            }

            return SetupCheckResult.Attention(Id, "lookup_failed", $"The DNS lookup of {host} failed. Check again in a moment.");
        }

        var loopback = Of(results, ProbeVerdict.Loopback);
        var other = Of(results, ProbeVerdict.Other);
        var notReached = Of(results, ProbeVerdict.NotReached);
        if (results.Any(result => result.Verdict == ProbeVerdict.Reached) && loopback.Count == 0 && other.Count == 0)
        {
            var detail = $"{host} resolves to this server.";
            if (notReached.Count > 0)
            {
                detail += $" Orvano could not reach {List(notReached)} from inside the server;{DockerIpv6Hint}";
            }

            if (lookup.HadError)
            {
                detail += " One of the A and AAAA lookups failed, so some addresses may be missing here.";
            }

            return SetupCheckResult.Passed(Id, "reaches_this_server", detail);
        }

        if (loopback.Count > 0)
        {
            return SetupCheckResult.Attention(Id, "loopback",
                $"{host} resolves to a loopback address ({List(loopback)}), which works only on this machine. Point it to the server's public address.");
        }

        if (other.Count > 0)
        {
            return SetupCheckResult.Attention(Id, "points_elsewhere",
                $"{host} resolves to {List(other)}, which is not this server. Point it to this server, and remove any old A or AAAA record.");
        }

        return SetupCheckResult.Attention(Id, "unreachable", string.Create(CultureInfo.InvariantCulture,
            $"{host} resolves to {List(lookup.Addresses)}, but Orvano could not reach itself there on port {port}. Check that ports 80 and 443 are open. Some cloud networks do not let a server reach its own public address; if browsers can open the console, that is all this is."));
    }

    /// <summary>The <c>https</c> verdict (AC-8) from the first reached address's handshake.</summary>
    public static SetupCheckResult JudgeHttps(string host, IReadOnlyList<ProbeResult> results, DateTimeOffset now)
    {
        const string Id = SetupCheckIds.Https;
        if (results.FirstOrDefault(result => result.Verdict == ProbeVerdict.Reached) is not { } first)
        {
            return SetupCheckResult.Attention(Id, "waiting_for_domain", $"HTTPS is checked once {host} reaches this server.");
        }

        var certificate = first.Certificate ?? new ProbeCertificate(SslPolicyErrors.RemoteCertificateNotAvailable, false, null, null, null);
        if (certificate.Errors != SslPolicyErrors.None || certificate.NotAfter is not { } notAfter)
        {
            return SetupCheckResult.Attention(Id, "untrusted", $"The certificate for {host} is not trusted by the system: {Failures(certificate, now)}.");
        }

        var issuer = certificate.IssuerOrganization ?? certificate.IssuerName;
        var date = notAfter.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        if (notAfter - now < ExpiringWithin)
        {
            return SetupCheckResult.Attention(Id, "expiring",
                $"The {issuer ?? "unnamed issuer's"} certificate expires on {date} and has not been renewed. Check the caddy logs.");
        }

        var detail = $"{(issuer is null ? "An unnamed issuer's" : issuer)} certificate, valid until {date}.";
        if (certificate.IssuerOrganization == "Let's Encrypt")
        {
            detail += " Caddy renews it on its own.";
        }

        return SetupCheckResult.Passed(Id, "trusted", detail);
    }

    /// <summary>The <c>sites_dns</c> verdict (AC-9) for the probe name's lookup and its addresses.</summary>
    public static SetupCheckResult JudgeSites(string sitesHost, Lookup lookup, IReadOnlyList<ProbeResult> results, IReadOnlyList<IPAddress> reached,
        IReadOnlyList<IPAddress> routing, string instanceHost)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        const string Id = SetupCheckIds.SitesDns;
        var name = $"*.{sitesHost}";
        var records = reached.Count > 0 ? AddressRecords(name, reached)
            : routing.Count > 0 ? AddressRecords(name, routing)
            : [new SetupDnsRecord(name, "CNAME", instanceHost)];
        if (lookup.Addresses.Count == 0)
        {
            return lookup.BothMissing
                ? SetupCheckResult.Attention(Id, "no_wildcard", "Add this record so hosted sites and preview links get their own addresses.", records)
                : SetupCheckResult.Attention(Id, "lookup_failed", $"The DNS lookup under {sitesHost} failed. Check again in a moment.", records);
        }

        if (results.All(result => result.Verdict == ProbeVerdict.Reached))
        {
            return SetupCheckResult.Passed(Id, "wildcard_ok", $"{name} points to this server.");
        }

        return results.Any(result => result.Verdict is ProbeVerdict.Other or ProbeVerdict.Loopback)
            ? SetupCheckResult.Attention(Id, "points_elsewhere", $"{name} points to {List(lookup.Addresses)}, which is not this server.", records)
            : SetupCheckResult.Attention(Id, "unreachable", $"{name} points to {List(lookup.Addresses)}, but Orvano could not reach itself there.", records);
    }

    /// <summary>A name's A and AAAA lookups together: at most 8 addresses, IPv4 first, in DNS order.</summary>
    public sealed record Lookup(IReadOnlyList<IPAddress> Addresses, bool BothMissing, bool HadError)
    {
        public static Lookup Of(AddressAnswer v4, AddressAnswer v6)
        {
            ArgumentNullException.ThrowIfNull(v4);
            ArgumentNullException.ThrowIfNull(v6);
            var addresses = v4.Addresses.Concat(v6.Addresses).Take(MaxAddresses).ToList();
            return new Lookup(addresses, v4.Kind == AddressAnswerKind.Missing && v6.Kind == AddressAnswerKind.Missing,
                v4.Kind == AddressAnswerKind.Error || v6.Kind == AddressAnswerKind.Error);
        }
    }

    private async Task<Lookup> LookupAsync(string name, CancellationToken cancellationToken)
    {
        var v4 = ResolveAsync(name, ipv6: false, cancellationToken);
        var v6 = ResolveAsync(name, ipv6: true, cancellationToken);
        return Lookup.Of(await v4.ConfigureAwait(false), await v6.ConfigureAwait(false));
    }

    // The deadline makes a lookup an error, never a throw out of the source.
    private async Task<AddressAnswer> ResolveAsync(string name, bool ipv6, CancellationToken cancellationToken)
    {
        try
        {
            return await dns.ResolveAsync(name, ipv6, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AddressAnswer.Error;
        }
    }

    private IReadOnlyList<IPAddress> RoutingAddresses() =>
        DomainRouting.TryParseAddresses(options.Value.Domains.RoutingAddresses, out var list, out _) ? list : [];

    private static SetupCheckResult Local(string id, string detail) => SetupCheckResult.Optional(id, "local", detail);

    private static List<SetupDnsRecord> AddressRecords(string name, IEnumerable<IPAddress> addresses) =>
    [
        .. addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => new SetupDnsRecord(name, "A", a.ToString())),
        .. addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).Select(a => new SetupDnsRecord(name, "AAAA", a.ToString())),
    ];

    private static List<IPAddress> Of(IEnumerable<ProbeResult> results, ProbeVerdict verdict) =>
        [.. results.Where(result => result.Verdict == verdict).Select(result => result.Address)];

    private static string List(IEnumerable<IPAddress> addresses) => string.Join(", ", addresses);

    private static string Failures(ProbeCertificate certificate, DateTimeOffset now)
    {
        var failures = new List<string>();
        if (certificate.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable) || certificate.NotAfter is null)
        {
            failures.Add("no certificate was sent");
        }

        if (certificate.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            failures.Add("the name does not match");
        }

        if (certificate.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            failures.Add(certificate.TimeInvalid || certificate.NotAfter < now ? "it has expired" : "it is not signed by a public authority");
        }

        return failures.Count == 0 ? "the system refused it" : string.Join(", and ", failures);
    }
}
