using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// What a site address serves (spec 0076, AC-10): the deployment, its fallback and the address's env texts; spec 0082 adds
/// the site's name, the deployment's kind, status and image, and the address's env map for a server instance.
/// </summary>
internal sealed record SiteRoute(ProjectId ProjectId, SiteId SiteId, SiteDeploymentId DeploymentId, string? Fallback, bool Production, EnvTexts Env)
{
    public string Site { get; init; } = "";

    public string Kind { get; init; } = SiteFrameworks.StaticName;

    public string Status { get; init; } = SiteDeploymentStates.Ready;

    public string? ImageId { get; init; }

    public IReadOnlyDictionary<string, string> EnvValues { get; init; } = SiteEnv.Empty;

    public bool IsNextJs => Kind == SiteFrameworks.NextJsName;

    /// <summary>The executor's warm key part: the deployment and the address kind (AC-9).</summary>
    public string InstanceKey => $"{DeploymentId}:{(Production ? "production" : "preview")}";
}

/// <summary>
/// The in memory route cache (spec 0076, AC-10): one entry per host label, a hit or a miss, kept
/// <c>Sites:Serve:RouteCacheSeconds</c>, at most <c>Sites:Serve:RouteCacheEntries</c>. A promote, rollback, env change or
/// delete on this process empties the site's entries at once; another process sees the change when its entries expire.
/// Only it and <c>Persistence/</c> name <c>sites.find_route</c>.
/// </summary>
internal sealed class RouteCache(NpgsqlDataSource database, IOptions<SitesOptions> options, SitesMetrics metrics, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>The route of <paramref name="label"/>, or null when the address serves nothing.</summary>
    public async Task<SiteRoute?> FindAsync(SiteLabel label, CancellationToken cancellationToken)
    {
        var key = label.Text;
        var now = time.GetUtcNow();
        if (_entries.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Route;
        }

        metrics.RouteMiss();
        var route = await LoadAsync(label, cancellationToken).ConfigureAwait(false);
        var ttl = TimeSpan.FromSeconds(options.Value.Serve.RouteCacheSeconds);
        if (ttl > TimeSpan.Zero)
        {
            if (_entries.Count >= options.Value.Serve.RouteCacheEntries)
            {
                Trim(now);
            }

            _entries[key] = new Entry(label.Name, route, now + ttl);
        }

        return route;
    }

    /// <summary>Drops every entry of the site, hits and misses alike.</summary>
    public void Forget(string siteName)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.Name == siteName)
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Drops one address's entry (its blob went missing).</summary>
    public void Forget(SiteLabel label) => _entries.TryRemove(label.Text, out _);

    private void Trim(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.Until <= now)
            {
                _entries.TryRemove(key, out _);
            }
        }

        if (_entries.Count >= options.Value.Serve.RouteCacheEntries)
        {
            _entries.Clear();
        }
    }

    private async Task<SiteRoute?> LoadAsync(SiteLabel label, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = SitesSql.Command("SELECT project_id, site_id, deployment_id, fallback, env::text, kind, status, image_id FROM sites.find_route($1, $2, $3)", connection, null,
            SitesSql.Text(label.Name), SitesSql.UuidOrNull(label.Deployment?.Value), SitesSql.Text(label.Alias));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var production = !label.IsPreview;
        var env = SiteEnv.FromJson(reader.GetString(4));
        return new SiteRoute(ProjectId.From(reader.GetGuid(0)), SiteId.From(reader.GetGuid(1)), SiteDeploymentId.From(reader.GetGuid(2)),
            SitesSql.TextOrNull(reader, 3), production, SiteEnv.Texts(env, production))
        {
            Site = label.Name,
            Kind = reader.GetString(5),
            Status = reader.GetString(6),
            ImageId = SitesSql.TextOrNull(reader, 7),
            EnvValues = env,
        };
    }

    private sealed record Entry(string Name, SiteRoute? Route, DateTimeOffset Until);
}
