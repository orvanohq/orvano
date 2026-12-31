using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Modules.Sites.Sites;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The instance's own hosts and the routing records a domain's owner creates (spec 0083, AC-1 and AC-3): a <c>CNAME</c> to
/// the routing target, plus <c>A</c> and <c>AAAA</c> records for each address the self hoster configured. Orvano never
/// guesses whether a name is an apex.
/// </summary>
internal sealed class DomainRouting
{
    public DomainRouting(IOptions<SitesOptions> options, IOptions<PublicUrlOptions> publicUrl, SiteAddresses addresses)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(publicUrl);
        ArgumentNullException.ThrowIfNull(addresses);
        string? api = null;
        if (PublicUrl.TryNormalize(publicUrl.Value.PublicUrl, out var origin, out _) && Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            api = uri.IdnHost.ToLowerInvariant();
        }

        var domains = options.Value.Domains;
        var target = !string.IsNullOrWhiteSpace(domains.RoutingTarget) && DomainNames.TryNormalize(domains.RoutingTarget, true, out var name, out _) ? name : api;
        Hosts = new InstanceHosts(api, ConsoleHost.ConsoleNameOf(publicUrl.Value), addresses.Base?.Host, target);
        var records = new List<RoutingRecord>();
        if (target is not null)
        {
            records.Add(new RoutingRecord("CNAME", target));
        }

        if (TryParseAddresses(domains.RoutingAddresses, out var list, out _))
        {
            records.AddRange(list.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => new RoutingRecord("A", a.ToString())));
            records.AddRange(list.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).Select(a => new RoutingRecord("AAAA", a.ToString())));
        }

        Records = records;
    }

    public InstanceHosts Hosts { get; }

    public IReadOnlyList<RoutingRecord> Records { get; }

    /// <summary>Parses the comma separated <c>Sites:Domains:RoutingAddresses</c>.</summary>
    public static bool TryParseAddresses(string? value, [NotNullWhen(true)] out IReadOnlyList<IPAddress>? addresses, out string? bad)
    {
        var list = new List<IPAddress>();
        addresses = list;
        bad = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        foreach (var entry in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPAddress.TryParse(entry, out var address))
            {
                bad = entry;
                addresses = null;
                return false;
            }

            list.Add(address);
        }

        return true;
    }
}

/// <summary>
/// Logs a warning at start when <c>Sites:Domains:AllowLocalNames</c> is on and <c>Api:PublicUrl</c> is not a loopback or
/// local name (spec 0083, AC-1): the setting is for test hosts and the AppHost only.
/// </summary>
internal sealed partial class DomainStartupWarning(IOptions<SitesOptions> options, DomainRouting routing,
    Microsoft.Extensions.Logging.ILogger<DomainStartupWarning> logger) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.Domains.AllowLocalNames && routing.Hosts.Api is { } api && !IsLocal(api))
        {
            LogLocalNames(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static bool IsLocal(string host) =>
        host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address))
        || !DomainNames.TryNormalize(host, allowLocalNames: false, out _, out _);

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Sites:Domains:AllowLocalNames is on while Api:PublicUrl is a public name: custom domains may use special use names such as .local and .test. Turn it off outside tests and local development")]
    private static partial void LogLocalNames(Microsoft.Extensions.Logging.ILogger logger);
}
