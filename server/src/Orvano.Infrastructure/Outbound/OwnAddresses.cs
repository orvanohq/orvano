using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Outbound;

/// <summary>The <c>Outbound</c> settings, plus the server's own names, which the platform and the Sites module add in code.</summary>
public sealed class OutboundOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Outbound";

    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IPAddress> _addresses = [];

    /// <summary>
    /// One comma separated list of the server's public addresses. When set, no own name is looked up (spec 0101, AC-3):
    /// for a server behind a CDN, whose addresses other sites share, or behind NAT. Compose: <c>ORVANO_OWN_ADDRESSES</c>.
    /// </summary>
    public string OwnAddresses { get; set; } = "";

    internal IReadOnlyCollection<string> Hosts => _hosts;

    internal IReadOnlyCollection<IPAddress> Addresses => _addresses;

    /// <summary>
    /// Adds a name whose addresses are this server's. A <c>localhost</c> name is left out: it is loopback, which the rule
    /// denies anyway, and not every resolver knows it.
    /// </summary>
    /// <param name="host">A host name or an address, with no port.</param>
    public void AddOwnHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (IPAddress.TryParse(host.Trim('[', ']'), out var address))
        {
            _addresses.Add(address);
        }
        else if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            _hosts.Add(host);
        }
    }

    /// <summary>Adds an address of this server.</summary>
    /// <param name="address">The address.</param>
    public void AddOwnAddress(IPAddress address) => _addresses.Add(address);

    internal static bool TryParse(string text, out List<IPAddress> addresses, out string? bad)
    {
        addresses = [];
        bad = null;
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPAddress.TryParse(part, out var address))
            {
                bad = part;
                return false;
            }

            addresses.Add(address);
        }

        return true;
    }
}

/// <summary>Checks the <c>Outbound</c> settings.</summary>
internal sealed class OutboundOptionsValidator : IValidateOptions<OutboundOptions>
{
    public ValidateOptionsResult Validate(string? name, OutboundOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return OutboundOptions.TryParse(options.OwnAddresses, out _, out var bad)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"The setting Outbound:OwnAddresses (ORVANO_OWN_ADDRESSES in Compose) must be comma separated IP addresses; '{bad}' is not one.");
    }
}

/// <summary>
/// This server's own addresses (spec 0101, AC-3): those of the machine's interfaces, and those its public names resolve to,
/// which a container cannot see on any interface. <see cref="GuardedConnector"/> refuses them, so no request to a URL a
/// tenant chose comes back in through the front door. The names are looked up again before a guarded connect once the last
/// answers are a minute old, and a failed lookup keeps its name's last answer, as a failed read of
/// the interfaces keeps the last list. Until every name and the interfaces had one answer since the start, nothing is known
/// and guarded connects are refused as a failed lookup.
/// </summary>
public sealed partial class OwnAddresses(IOptions<OutboundOptions> options, IOutboundDns dns, TimeProvider time, ILogger<OwnAddresses> logger)
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, IPAddress[]> _byHost = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _startedAt = DateTimeOffset.MinValue;
    private Task _refresh = Task.CompletedTask;
    private IReadOnlyList<IPAddress>? _interfaces;
    private volatile IReadOnlySet<IPAddress>? _known;

    /// <summary>Reads the interfaces' addresses, null when that fails. Tests replace it.</summary>
    internal Func<IReadOnlyList<IPAddress>?> ReadInterfaces { get; init; } = OutboundAddressRule.LocalAddresses;

    /// <summary>The addresses as last read, or <see langword="null"/> while a name or the interfaces still wait for a first answer.</summary>
    public IReadOnlySet<IPAddress>? Known => _known;

    /// <summary>The addresses, looked up again first when they are older than a minute.</summary>
    /// <param name="cancellationToken">Stops waiting for the lookup, not the lookup.</param>
    public async ValueTask<IReadOnlySet<IPAddress>?> CurrentAsync(CancellationToken cancellationToken)
    {
        Task refresh;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_refresh.IsCompleted && now - _startedAt >= (_known is null ? RetryAfter : RefreshAfter))
            {
                _startedAt = now;
                _refresh = RefreshAsync();
            }

            refresh = _refresh;
        }

        await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        return _known;
    }

    // One at a time, and it never throws.
    private async Task RefreshAsync()
    {
        var settings = options.Value;
        _ = OutboundOptions.TryParse(settings.OwnAddresses, out var configured, out _);
        var hosts = configured.Count > 0 ? [] : settings.Hosts;
        var answers = await Task.WhenAll(hosts.Select(async host => (Host: host, Addresses: await LookUpAsync(host).ConfigureAwait(false)))).ConfigureAwait(false);
        foreach (var (host, addresses) in answers)
        {
            if (addresses is not null)
            {
                _byHost[host] = addresses;
            }
        }

        if (hosts.FirstOrDefault(host => !_byHost.ContainsKey(host)) is { } missing)
        {
            LogUnknown(logger, missing);
            return;
        }

        _interfaces = ReadInterfaces() ?? _interfaces;
        if (_interfaces is null)
        {
            LogInterfacesUnknown(logger);
            return;
        }

        _known = _interfaces
            .Concat(settings.Addresses).Concat(configured).Concat(hosts.SelectMany(host => _byHost[host]))
            .Select(OutboundAddressRule.Embedded).ToHashSet();
    }

    // Null when nothing was learned. A name that does not exist is an answer: a sites domain often has only a wildcard record.
    private async Task<IPAddress[]?> LookUpAsync(string host)
    {
        try
        {
            using var timeout = new CancellationTokenSource(LookupTimeout);
            return await dns.ResolveAsync(host, timeout.Token).WaitAsync(LookupTimeout).ConfigureAwait(false);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            return [];
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or TimeoutException or ArgumentException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server's own name {Host} could not be looked up yet, so requests to addresses tenants chose (webhooks, SMTP servers) wait. If this server has no working DNS, set Outbound:OwnAddresses (ORVANO_OWN_ADDRESSES) to its public addresses")]
    private static partial void LogUnknown(ILogger logger, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server's own network interfaces could not be read yet, so requests to addresses tenants chose (webhooks, SMTP servers) wait")]
    private static partial void LogInterfacesUnknown(ILogger logger);
}
