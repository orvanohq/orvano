using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Builds;

/// <summary>Queues the rebuild of an image the executor no longer holds (spec 0092, AC-18): the walk after a restore and an activation.</summary>
internal static class ImageRebuilds
{
    /// <summary>
    /// Marks the succeeded build and queues its rebuild in the caller's transaction, under the project's wall. False when the
    /// build went or already waits for one.
    /// </summary>
    public static async Task<bool> QueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IJobQueue queue, OrganizationId? organizationId,
        ProjectId projectId, BuildId buildId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var command = FunctionsSql.Command("""
            UPDATE functions.builds SET rebuild_queued_at = $3
             WHERE id = $1 AND project_id = $2 AND status = 'succeeded' AND rebuild_queued_at IS NULL
            """, connection, transaction, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Time(now)))
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return false;
            }
        }

        await queue.EnqueueAsync(connection, transaction, FunctionsJobs.RebuildImage, new RebuildImage(projectId, buildId),
            new EnqueueOptions { DedupeKey = $"functions.rebuild_image:{buildId}", OrganizationId = organizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        return true;
    }
}
