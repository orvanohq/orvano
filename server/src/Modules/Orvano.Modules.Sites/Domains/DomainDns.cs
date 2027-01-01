using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DnsClient;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Sites.Domains;

/// <summary>What one ownership lookup found (spec 0083, AC-5 and AC-7).</summary>
internal enum DnsAnswer
{
    /// <summary>A TXT record at the challenge name holds <c>orvano-verify=&lt;token&gt;</c>.</summary>
    Present,

    /// <summary>The name does not exist, has no TXT record, or only other values: a definite absence.</summary>
    Missing,

    /// <summary>A timeout, <c>SERVFAIL</c>, <c>REFUSED</c>, a broken answer, too many records, or no free query slot: nothing is known.</summary>
    Error,
}

/// <summary>What one address lookup found (spec 0091, AC-6).</summary>
internal enum AddressAnswerKind
{
    /// <summary>One or more addresses of the asked type.</summary>
    Found,

    /// <summary><c>NXDOMAIN</c>, or no record of the asked type: a definite absence.</summary>
    Missing,

    /// <summary>A timeout, <c>SERVFAIL</c>, <c>REFUSED</c>, truncation, a broken answer, too many addresses, or no free query slot.</summary>
    Error,
}

/// <summary>The answer to one <c>A</c> or <c>AAAA</c> question: its kind and, when found, the addresses in DNS order.</summary>
internal sealed record AddressAnswer(AddressAnswerKind Kind, IReadOnlyList<IPAddress> Addresses)
{
    public static AddressAnswer Missing { get; } = new(AddressAnswerKind.Missing, []);

    public static AddressAnswer Error { get; } = new(AddressAnswerKind.Error, []);
}

/// <summary>The DNS lookups of the Sites module, a seam so tests can plant records (<c>FakeDomainDns</c>).</summary>
internal interface IDomainDns
{
    /// <summary>Asks for the TXT records at <c>_orvano-challenge.&lt;domain&gt;</c> and whether one holds the token. Never throws but for cancellation.</summary>
    Task<DnsAnswer> CheckAsync(string domain, string token, CancellationToken cancellationToken);

    /// <summary>
    /// Asks for the <c>A</c> (<paramref name="ipv6"/> false) or <c>AAAA</c> records of one of the operator's own names, the
    /// instance host or a name under the sites host (spec 0091, AC-6 and AC-9), following any CNAME chain. Never throws but
    /// for cancellation.
    /// </summary>
    Task<AddressAnswer> ResolveAsync(string name, bool ipv6, CancellationToken cancellationToken);
}

/// <summary>
/// The only code that asks DNS about a tenant's domain (spec 0083, AC-7; <c>DomainDnsAllowListTests</c>). It asks one question,
/// <c>TXT</c> at <c>_orvano-challenge.&lt;domain&gt;</c> with recursion desired, and for the setup check (spec 0091, AC-6)
/// the <c>A</c> and <c>AAAA</c> records of the operator's own names, of the resolvers in
/// <c>Sites:Domains:Dns:Servers</c> (or the system's), with its cache off, a timeout and one retry, at most
/// <c>MaxConcurrent</c> at once. It never connects to the domain and logs nothing: no name, record or answer.
/// </summary>
internal sealed class DomainDns : IDomainDns, IDisposable
{
    private const int MaxRecords = 64;

    /// <summary>The most addresses of one type an answer may hold (spec 0091, AC-6); more is an error.</summary>
    public const int MaxAddresses = 16;

    private const int MaxRecordBytes = 1024;

    private readonly SemaphoreSlim _slots;
    private readonly SiteDomainDnsOptions _options;
    private LookupClient? _fixedClient;

    /// <summary>The lookup of a resolver given by name, a seam for the tests.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Lookup { get; init; } = Dns.GetHostAddressesAsync;

    public DomainDns(IOptions<SitesOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.Domains.Dns;
        _slots = new SemaphoreSlim(_options.MaxConcurrent, _options.MaxConcurrent);
    }

    public async Task<DnsAnswer> CheckAsync(string domain, string token, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromMilliseconds(_options.TimeoutMs);
        if (!await _slots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return DnsAnswer.Error;
        }

        try
        {
            var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
            if (client is null)
            {
                return DnsAnswer.Error;
            }

            IDnsQueryResponse response;
            try
            {
                response = await client.QueryAsync(DomainTokens.RecordName(domain), QueryType.TXT, QueryClass.IN, cancellationToken).ConfigureAwait(false);
            }
            catch (DnsResponseException)
            {
                return DnsAnswer.Error;
            }
            catch (SocketException)
            {
                return DnsAnswer.Error;
            }
            catch (TimeoutException)
            {
                return DnsAnswer.Error;
            }

            return Read(response, DomainTokens.RecordValue(token));
        }
        finally
        {
            _slots.Release();
        }
    }

    public async Task<AddressAnswer> ResolveAsync(string name, bool ipv6, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromMilliseconds(_options.TimeoutMs);
        if (!await _slots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return AddressAnswer.Error;
        }

        try
        {
            var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
            if (client is null)
            {
                return AddressAnswer.Error;
            }

            IDnsQueryResponse response;
            try
            {
                response = await client.QueryAsync(name, ipv6 ? QueryType.AAAA : QueryType.A, QueryClass.IN, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is DnsResponseException or SocketException or TimeoutException)
            {
                return AddressAnswer.Error;
            }

            return ReadAddresses(response, ipv6);
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();

    /// <summary>An address answer's verdict: pure, so the unit tests cover every case.</summary>
    internal static AddressAnswer ReadAddresses(IDnsQueryResponse response, bool ipv6)
    {
        if (response.HasError)
        {
            return response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain ? AddressAnswer.Missing : AddressAnswer.Error;
        }

        if (response.Header.ResultTruncated)
        {
            return AddressAnswer.Error;
        }

        var addresses = ipv6
            ? response.Answers.AaaaRecords().Select(record => record.Address).ToList()
            : response.Answers.ARecords().Select(record => record.Address).ToList();
        return Addresses(addresses);
    }

    /// <summary>Found with the addresses, missing with none, an error past <see cref="MaxAddresses"/>.</summary>
    internal static AddressAnswer Addresses(IReadOnlyList<IPAddress> addresses) => addresses.Count switch
    {
        0 => AddressAnswer.Missing,
        > MaxAddresses => AddressAnswer.Error,
        _ => new AddressAnswer(AddressAnswerKind.Found, addresses),
    };

    /// <summary>The answer's verdict: pure, so the unit tests cover every case.</summary>
    internal static DnsAnswer Read(IDnsQueryResponse response, string expected)
    {
        if (response.HasError)
        {
            return response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain ? DnsAnswer.Missing : DnsAnswer.Error;
        }

        if (response.Header.ResultTruncated)
        {
            return DnsAnswer.Error;
        }

        var records = response.Answers.TxtRecords().ToList();
        return Match(records.Select(r => (IReadOnlyCollection<string>)r.Text).ToList(), expected);
    }

    /// <summary>Whether one record's joined strings equal <paramref name="expected"/>, compared in constant time; too many or too large records are an error.</summary>
    internal static DnsAnswer Match(IReadOnlyList<IReadOnlyCollection<string>> records, string expected)
    {
        if (records.Count > MaxRecords)
        {
            return DnsAnswer.Error;
        }

        var want = Encoding.UTF8.GetBytes(expected);
        var found = false;
        foreach (var record in records)
        {
            var joined = Encoding.UTF8.GetBytes(string.Concat(record));
            if (joined.Length > MaxRecordBytes)
            {
                return DnsAnswer.Error;
            }

            found |= joined.Length == want.Length && CryptographicOperations.FixedTimeEquals(joined, want);
        }

        return found ? DnsAnswer.Present : DnsAnswer.Missing;
    }

    // Resolvers given as addresses (or none, the system's) make one client for the process. A resolver given by name is
    // looked up through the system resolver at each check, as the spec says, so a lookup that fails once (the resolver's
    // container not up yet) costs only that check, never every later one.
    private async Task<LookupClient?> ClientAsync(CancellationToken cancellationToken)
    {
        if (_fixedClient is { } fixedClient)
        {
            return fixedClient;
        }

        if (!DnsServers.TryParse(_options.Servers, out var entries, out _))
        {
            return null;
        }

        var servers = new List<NameServer>();
        var named = false;
        foreach (var (host, port) in entries)
        {
            if (IPAddress.TryParse(host, out var address))
            {
                servers.Add(new NameServer(address, port));
                continue;
            }

            // Only the operator's resolver name is ever looked up here; never a tenant's name.
            // On Linux a lookup that has started does not look at its token, so the wait does.
            named = true;
            try
            {
                foreach (var resolved in await Lookup(host, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    servers.Add(new NameServer(resolved, port));
                }
            }
            catch (SocketException)
            {
                // This resolver is unknown right now; the others, if any, still answer.
            }
        }

        if (named && servers.Count == 0)
        {
            return null;
        }

        var client = Build(servers);
        if (!named)
        {
            _fixedClient = client;
        }

        return client;
    }

    private LookupClient Build(List<NameServer> servers)
    {
        var options = servers.Count > 0 ? new LookupClientOptions([.. servers]) : new LookupClientOptions();
        options.UseCache = false;
        options.Recursion = true;
        options.Timeout = TimeSpan.FromMilliseconds(_options.TimeoutMs);
        options.Retries = 1;
        options.ThrowDnsErrors = false;
        options.UseTcpFallback = true;
        options.ContinueOnDnsError = true;
        options.ContinueOnEmptyResponse = false;
        options.EnableAuditTrail = false;
        return new LookupClient(options);
    }
}

/// <summary>The <c>Sites:Domains:Dns:Servers</c> list: comma separated <c>address[:port]</c>, <c>[v6]:port</c> or <c>name[:port]</c>.</summary>
internal static class DnsServers
{
    public static bool TryParse(string? value, [NotNullWhen(true)] out IReadOnlyList<(string Host, int Port)>? servers, out string? bad)
    {
        var list = new List<(string, int)>();
        servers = list;
        bad = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryEntry(raw, out var host, out var port))
            {
                bad = raw;
                servers = null;
                return false;
            }

            list.Add((host, port));
        }

        return true;
    }

    private static bool TryEntry(string entry, out string host, out int port)
    {
        host = entry;
        port = 53;
        if (IPAddress.TryParse(entry, out _))
        {
            return true;
        }

        if (IPEndPoint.TryParse(entry, out var endpoint) && endpoint.Port != 0)
        {
            host = endpoint.Address.ToString();
            port = endpoint.Port;
            return true;
        }

        var colon = entry.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(entry[(colon + 1)..], out port) || port is < 1 or > 65535)
            {
                return false;
            }

            host = entry[..colon];
        }

        return Uri.CheckHostName(host) == UriHostNameType.Dns;
    }
}
