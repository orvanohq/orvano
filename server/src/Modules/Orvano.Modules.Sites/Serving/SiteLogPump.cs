using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Executor;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// Moves the site instances' output and lifecycle lines from the executor's buffer into the tenant log stream (spec 0082,
/// AC-12): drains every second while there is output, backs off to 10 seconds while the executor is away, and writes each
/// line through a <c>Site</c> builder after finding its deployment by ID in its own project (a line of a deleted deployment
/// is dropped). It never logs a line's text.
/// </summary>
internal sealed partial class SiteLogPump(
    IServiceScopeFactory scopes,
    NpgsqlDataSource database,
    ITenantLog tenantLog,
    IOptions<ExecutorOptions> executorOptions,
    IOptions<SitesOptions> sitesOptions,
    TimeProvider time,
    ILogger<SiteLogPump> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan Backoff = TimeSpan.FromSeconds(10);

    /// <summary>How long a deployment's site name (or its absence) is remembered.</summary>
    public static readonly TimeSpan LookupLifetime = TimeSpan.FromSeconds(10);

    private const int MaxRemembered = 10_000;

    private readonly Dictionary<SiteDeploymentId, (string? Site, DateTimeOffset At)> _sites = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(executorOptions.Value.BaseUrl) || string.IsNullOrEmpty(sitesOptions.Value.BaseUrl))
        {
            return;
        }

        var failing = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                var full = await DrainOnceAsync(stoppingToken).ConfigureAwait(false);
                failing = false;
                if (full)
                {
                    wait = TimeSpan.Zero;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is ExecutorUnavailableException or HttpRequestException or NpgsqlException or TimeoutException)
            {
                if (!failing)
                {
                    LogUnavailable(logger, e.GetType().Name);
                }

                failing = true;
                wait = Backoff;
            }

            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>One drain: answers whether it was full (more may be waiting).</summary>
    public async Task<bool> DrainOnceAsync(CancellationToken cancellationToken)
    {
        SandboxSiteLogs logs;
        await using (var scope = scopes.CreateAsyncScope())
        {
            logs = await scope.ServiceProvider.GetRequiredService<IExecutorClient>().DrainSiteLogsAsync(cancellationToken).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        foreach (var drop in logs.Dropped)
        {
            if (drop.Count > 0 && ProjectId.TryParse(drop.ProjectId, null, out var project))
            {
                tenantLog.Write(TenantLogEntry.SiteLinesDropped(project, now, drop.Count));
            }
        }

        var unknown = 0;
        foreach (var line in logs.Lines)
        {
            if (!ProjectId.TryParse(line.ProjectId, null, out var projectId) || !TryParseKey(line.Key, out var deploymentId, out var production))
            {
                unknown++;
                continue;
            }

            var site = await SiteOfAsync(projectId, deploymentId, now, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                unknown++;
                continue;
            }

            tenantLog.Write(line.Stream switch
            {
                "started" => TenantLogEntry.SiteInstanceStarted(projectId, line.At, site, deploymentId, production, line.SandboxId, StartMs(line.Line)),
                "stopped" => TenantLogEntry.SiteInstanceStopped(projectId, line.At, site, deploymentId, production, line.SandboxId, line.Reason ?? "stopped"),
                _ => TenantLogEntry.SiteLine(projectId, line.At, site, deploymentId, production, line.SandboxId, line.Stream, line.Line),
            });
        }

        if (unknown > 0)
        {
            LogDropped(logger, unknown);
        }

        return logs.Lines.Count >= SandboxSiteRequests.MaxDrainLines;
    }

    /// <summary>Parses a warm key, <c>&lt;deployment ID&gt;:&lt;production|preview&gt;</c>.</summary>
    internal static bool TryParseKey(string key, out SiteDeploymentId deploymentId, out bool production)
    {
        deploymentId = default;
        production = false;
        var colon = key.LastIndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        var environment = key[(colon + 1)..];
        if (environment is not ("production" or "preview") || !SiteDeploymentId.TryParse(key[..colon], null, out deploymentId))
        {
            return false;
        }

        production = environment == "production";
        return true;
    }

    /// <summary>The start time in the executor's <c>instance &lt;id&gt; started in &lt;ms&gt; ms</c> line, or null.</summary>
    internal static long? StartMs(string line)
    {
        const string Suffix = " ms";
        var marker = line.LastIndexOf(" started in ", StringComparison.Ordinal);
        if (marker < 0 || !line.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return null;
        }

        var start = marker + " started in ".Length;
        return long.TryParse(line.AsSpan(start, line.Length - start - Suffix.Length), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : null;
    }

    private async Task<string?> SiteOfAsync(ProjectId projectId, SiteDeploymentId deploymentId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_sites.TryGetValue(deploymentId, out var known) && now - known.At < LookupLifetime)
        {
            return known.Site;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        string? site;
        await using (var command = SitesSql.Command("""
            SELECT s.name FROM sites.deployments d JOIN sites.sites s ON s.id = d.site_id WHERE d.id = $1 AND d.project_id = $2
            """, connection, transaction, SitesSql.Uuid(deploymentId.Value), SitesSql.Uuid(projectId.Value)))
        {
            site = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (_sites.Count >= MaxRemembered)
        {
            _sites.Clear();
        }

        _sites[deploymentId] = (site, now);
        return site;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The site log pump cannot drain the executor ({Failure}); it tries again every 10 seconds")]
    private static partial void LogUnavailable(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The site log pump dropped {Count} lines of unknown or deleted deployments")]
    private static partial void LogDropped(ILogger logger, int count);
}
