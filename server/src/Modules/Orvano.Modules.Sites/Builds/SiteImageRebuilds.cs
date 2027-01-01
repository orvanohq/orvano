using Npgsql;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Builds;

/// <summary>Queues the rebuild of a Next.js image the executor no longer holds (spec 0092, AC-18): the walk after a restore, a promote, a rollback and a domain pinned to a deployment.</summary>
internal static class SiteImageRebuilds
{
    /// <summary>
    /// The deployment <paramref name="next"/> picks for the site, when it is a ready Next.js one whose image the executor no
    /// longer holds, else null. One already in production counts too, so the same change again repairs it. Read in a transaction
    /// of its own, so the executor is asked outside any.
    /// </summary>
    public static async Task<SiteDeploymentId?> FindGoneAsync(SitesDbContext db, IExecutorClient executor, ProjectId projectId, string site,
        Func<SiteRow, SiteDeploymentId?> next, CancellationToken cancellationToken)
    {
        DeploymentRow? target = null;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            if (await SiteStore.FindAsync(connection, raw, projectId, site, cancellationToken).ConfigureAwait(false) is { } row
                && next(row) is { } id)
            {
                target = await DeploymentStore.FindAsync(connection, raw, row.Id, id, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return target is { IsNextJs: true, Status: SiteDeploymentStates.Ready }
            && await executor.IsImageGoneAsync(projectId.ToString(), target.Id.ToString(), cancellationToken).ConfigureAwait(false)
            ? target.Id
            : null;
    }

    /// <summary>
    /// Marks the ready Next.js deployment and queues its rebuild in the caller's transaction, under the project's wall. False
    /// when the deployment went or already waits for one.
    /// </summary>
    public static async Task<bool> QueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IJobQueue queue, OrganizationId? organizationId,
        ProjectId projectId, SiteDeploymentId deploymentId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var command = SitesSql.Command("""
            UPDATE sites.deployments SET rebuild_queued_at = $3
             WHERE id = $1 AND project_id = $2 AND kind = 'nextjs' AND status = 'ready' AND rebuild_queued_at IS NULL
            """, connection, transaction, SitesSql.Uuid(deploymentId.Value), SitesSql.Uuid(projectId.Value), SitesSql.Time(now)))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return false;
            }
        }

        await queue.EnqueueAsync(connection, transaction, SitesJobs.RebuildImage, new RebuildSiteImage(projectId, deploymentId),
            new EnqueueOptions { DedupeKey = $"sites.rebuild_image:{deploymentId}", OrganizationId = organizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        return true;
    }
}
