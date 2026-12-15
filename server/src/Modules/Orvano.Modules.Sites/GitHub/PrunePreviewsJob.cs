using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>
/// The daily <c>sites.prune_previews</c> (spec 0087, AC-13): per site holding a candidate (<c>sites.prunable_sites</c>),
/// under its file lock taken without waiting, deletes the closed aliases past <c>Sites:GitHub:PreviewRetention</c> and the
/// aliases idle past <c>IdleAliasRetention</c>, then the final GitHub preview deployments past the retention that were
/// never in production and that no pointer, alias or custom domain names (at most <c>PrunePerRun</c> a run), the site's
/// blob rows no file names any more, and queues the image removal of the deleted Next.js deployments. The blob files go
/// with the daily <c>sites.sweep</c>.
/// </summary>
internal sealed class PrunePreviewsJob(
    SitesDbContext db,
    IProjectDirectory projects,
    SiteFileLock fileLock,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    PreviewAliases aliases,
    RouteCache routes,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    TimeProvider time) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var settings = options.Value.GitHub;
        var now = time.GetUtcNow();
        var before = now - settings.PreviewRetention;
        var idleBefore = now - settings.IdleAliasRetention;
        var budget = settings.PrunePerRun;
        List<(SiteId Site, ProjectId Project)> candidates = [];
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            await using var command = SitesSql.Command("SELECT site_id, project_id FROM sites.prunable_sites($1, $2, $3)", connection, raw,
                SitesSql.Time(before), SitesSql.Time(idleBefore), SitesSql.Int(budget));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((SiteId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1))));
            }
        }

        foreach (var (siteId, projectId) in candidates)
        {
            if (budget <= 0)
            {
                break;
            }

            await using var held = await fileLock.TryTakeAsync(siteId, cancellationToken).ConfigureAwait(false);
            if (held is null)
            {
                continue;
            }

            budget -= await PruneSiteAsync(siteId, projectId, before, idleBefore, budget, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> PruneSiteAsync(SiteId siteId, ProjectId projectId, DateTimeOffset before, DateTimeOffset idleBefore, int budget, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return 0;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        await SitesSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var site = await SiteStore.FindByIdAsync(connection, raw, projectId, siteId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return 0;
        }

        var organizationId = project.OrganizationId;
        var aliasesGone = await aliases.DeleteAsync(connection, raw, organizationId, site,
            a => (a.ClosedAt is { } closed && closed < before) || a.UpdatedAt < idleBefore, now, cancellationToken).ConfigureAwait(false);
        var gone = await DeleteDeploymentsAsync(connection, raw, organizationId, site, before, budget, now, cancellationToken).ConfigureAwait(false);
        if (gone.Count > 0)
        {
            await using (var blobs = SitesSql.Command("""
                DELETE FROM sites.blobs b
                 WHERE b.site_id = $1
                   AND NOT EXISTS (SELECT 1 FROM sites.deployment_files f JOIN sites.deployments d ON d.id = f.deployment_id
                                    WHERE d.site_id = b.site_id AND f.sha256 = b.sha256)
                """, connection, raw, SitesSql.Uuid(siteId.Value)))
            {
                await blobs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var images = gone.Where(g => g.HadImage).Select(g => g.Id).ToList();
            if (images.Count > 0)
            {
                await queue.EnqueueAsync(connection, raw, SitesJobs.DeleteImages, new DeleteSiteImages(projectId, images),
                    new EnqueueOptions { OrganizationId = organizationId, ProjectId = projectId, RunAt = now + SitesJobs.ImageRemovalDelay },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (aliasesGone + gone.Count > 0)
        {
            routes.Forget(site.Name);
        }

        if (aliasesGone > 0)
        {
            metrics.PreviewsPruned("alias", aliasesGone);
        }

        foreach (var kind in gone.GroupBy(g => g.Kind))
        {
            metrics.PreviewsPruned(kind.Key, kind.Count());
        }

        return gone.Count;
    }

    private async Task<List<(SiteDeploymentId Id, string Kind, bool HadImage)>> DeleteDeploymentsAsync(NpgsqlConnection connection, NpgsqlTransaction raw,
        OrganizationId organizationId, SiteRow site, DateTimeOffset before, int budget, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var gone = new List<(SiteDeploymentId Id, string Kind, bool HadImage)>();
        await using (var command = SitesSql.Command("""
            DELETE FROM sites.deployments d
             WHERE d.id IN (
                SELECT x.id FROM sites.deployments x
                 WHERE x.site_id = $1 AND x.git_target = 'preview' AND x.status IN ('ready', 'failed', 'expired') AND x.created_at < $2
                   AND x.promoted_at IS NULL AND x.id IS DISTINCT FROM $3 AND x.id IS DISTINCT FROM $4
                   AND NOT EXISTS (SELECT 1 FROM sites.aliases a WHERE a.site_id = x.site_id AND a.deployment_id = x.id)
                   AND NOT EXISTS (SELECT 1 FROM sites.domains m WHERE m.site_id = x.site_id AND m.deployment_id = x.id)
                 ORDER BY x.created_at, x.id
                 LIMIT $5)
            RETURNING d.id, d.kind, d.image_id IS NOT NULL
            """, connection, raw, SitesSql.Uuid(site.Id.Value), SitesSql.Time(before), SitesSql.UuidOrNull(site.Production?.Value),
            SitesSql.UuidOrNull(site.Previous?.Value), SitesSql.Int(budget)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                gone.Add((SiteDeploymentId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        foreach (var (id, kind, _) in gone)
        {
            await outbox.WriteAsync(connection, raw, SiteDeploymentDeleted.Definition, organizationId, site.ProjectId, null,
                new SiteDeploymentDeleted(site.Id, site.Name, id, kind, "retention"), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(SiteDeploymentDeleted.Type, "site_deployment", id.ToString(),
                AuditDiff.Of([("site", site.Name), ("kind", kind)], null), organizationId, site.ProjectId, now), cancellationToken).ConfigureAwait(false);
        }

        return gone;
    }
}
