using System.Collections.Frozen;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The custom domain host set (spec 0083, AC-8): every domain's host with its project, status and target, read through
/// <c>sites.domain_routes</c> at start, every <c>Sites:Domains:RefreshSeconds</c> and at once after a change on this
/// process. One entry per host, the verified row when there is one. A row whose host the instance answers on itself is
/// skipped with an error log, so a later settings change cannot let a tenant shadow the console or a site address. Only it
/// and <c>Persistence/</c> name <c>sites.domain_routes</c>.
/// </summary>
internal sealed partial class DomainRoutes(NpgsqlDataSource database, IOptions<SitesOptions> options, DomainRouting routing, TimeProvider time,
    ILogger<DomainRoutes> logger) : ICustomDomainRoutes, IDisposable
{
    private static readonly TimeSpan MinAskInterval = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile FrozenDictionary<string, CustomDomainRoute> _routes = FrozenDictionary<string, CustomDomainRoute>.Empty;
    private DateTimeOffset _lastStarted = DateTimeOffset.MinValue;
    private long _reads;

    public void Dispose() => _gate.Dispose();

    public CustomDomainRoute? Find(string? hostHeader) =>
        DomainNames.HostOf(hostHeader) is { } host && _routes.TryGetValue(host, out var route) ? route : null;

    /// <summary>Reads the set again, unless a read that began after this call already finished. A failed read keeps the last set.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken) => RefreshAsync(TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// The ask endpoint's refresh on a miss (AC-11): single flight and at most one read a second on this process, so a flood
    /// of handshakes with random names costs at most one read a second.
    /// </summary>
    public Task RefreshNowAsync(CancellationToken cancellationToken) => RefreshAsync(MinAskInterval, cancellationToken);

    private async Task RefreshAsync(TimeSpan minInterval, CancellationToken cancellationToken)
    {
        var seen = Interlocked.Read(ref _reads);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A read that began after this call and has finished (the gate is ours now) is fresh enough.
            if (Interlocked.Read(ref _reads) > seen || (minInterval > TimeSpan.Zero && time.GetUtcNow() - _lastStarted < minInterval))
            {
                return;
            }

            Interlocked.Increment(ref _reads);
            _lastStarted = time.GetUtcNow();
            try
            {
                _routes = await LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogReadFailed(logger, exception.GetType().Name);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<FrozenDictionary<string, CustomDomainRoute>> LoadAsync(CancellationToken cancellationToken)
    {
        var max = options.Value.Domains.MaxRoutes;
        var hosts = routing.Hosts;
        var routes = new Dictionary<string, CustomDomainRoute>(StringComparer.Ordinal);
        var count = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = SitesSql.Command(
            "SELECT domain, project_id, id, status, site_name, deployment_id, function_id FROM sites.domain_routes($1)", connection, null, SitesSql.Int(max + 1));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (++count > max)
            {
                LogTooMany(logger, max);
                break;
            }

            var host = reader.GetString(0);
            var id = DomainId.From(reader.GetGuid(2));
            if (DomainNames.IsReserved(host, hosts))
            {
                LogReserved(logger, id.ToString());
                continue;
            }

            // Verified rows come first, so the first row of a host is the one that may route.
            if (routes.ContainsKey(host))
            {
                continue;
            }

            routes[host] = new CustomDomainRoute(id, ProjectId.From(reader.GetGuid(1)), reader.GetString(3) == DomainRow.Verified, SitesSql.TextOrNull(reader, 4),
                SitesSql.GuidOrNull(reader, 5) is { } deployment ? SiteDeploymentId.From(deployment) : null,
                SitesSql.GuidOrNull(reader, 6) is { } function ? FunctionId.From(function) : null);
        }

        return routes.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// Every function a domain row names, by project, read through <c>sites.domain_routes</c> for the daily sweep's dangling
    /// target check (spec 0083, AC-12). Rows past <c>MaxRoutes</c> wait for a later day.
    /// </summary>
    public async Task<Dictionary<ProjectId, HashSet<FunctionId>>> FunctionTargetsAsync(CancellationToken cancellationToken)
    {
        var targets = new Dictionary<ProjectId, HashSet<FunctionId>>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = SitesSql.Command("SELECT project_id, function_id FROM sites.domain_routes($1) WHERE function_id IS NOT NULL", connection, null,
            SitesSql.Int(options.Value.Domains.MaxRoutes));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var project = ProjectId.From(reader.GetGuid(0));
            if (!targets.TryGetValue(project, out var functions))
            {
                targets[project] = functions = [];
            }

            functions.Add(FunctionId.From(reader.GetGuid(1)));
        }

        return targets;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading the custom domain host set failed ({ErrorType}); the last set stays in use")]
    private static partial void LogReadFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The custom domain host set holds more than {Max} rows (Sites:Domains:MaxRoutes); the rest do not route")]
    private static partial void LogTooMany(ILogger logger, int max);

    [LoggerMessage(Level = LogLevel.Error, Message = "Custom domain {DomainId} names a host the instance answers on itself (Api:PublicUrl, Sites:BaseUrl or Sites:Domains:RoutingTarget); it is skipped and never routes")]
    private static partial void LogReserved(ILogger logger, string domainId);
}

/// <summary>Reads the host set once the database is ready and every <c>Sites:Domains:RefreshSeconds</c> (AC-8).</summary>
internal sealed class DomainRoutesRefresh(DomainRoutes routes, DatabaseReadiness readiness, IOptions<SitesOptions> options, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Startup failed; the host is stopping and logs why.
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.Domains.RefreshSeconds), time);
        do
        {
            await routes.RefreshAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
