using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Persistence;

namespace Orvano.Modules.Webhooks.Cleanup;

/// <summary>
/// <c>webhooks.dispatch</c> (spec 0058, AC-5): every 5 minutes, for each project under its wall, queues a lane for
/// every endpoint with an open message due for over a minute and no live lease, so a lane whose holder died is taken
/// again. Its dedupe key carries the 5 minute round, so a sweep job still queued blocks only the same round. Writes
/// nothing but job rows.
/// </summary>
internal sealed partial class DispatchSweepJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IJobQueue queue,
    TimeProvider time,
    ILogger<DispatchSweepJob> logger) : IJobHandler<NoPayload>
{
    /// <summary>How long a due message waits before the sweep restarts its lane.</summary>
    public static readonly TimeSpan DueFor = TimeSpan.FromMinutes(1);

    /// <summary>The length of one sweep round, in seconds.</summary>
    public const long RoundSeconds = 300;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var round = now.ToUnixTimeSeconds() / RoundSeconds;
        var restarted = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await WebhooksSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            foreach (var webhookId in await MessageStore.StrandedEndpointsAsync(connection, transaction, project.Id, now - DueFor, now, cancellationToken).ConfigureAwait(false))
            {
                var queued = await queue.EnqueueAsync(connection, transaction, WebhookJobs.Deliver, new DeliverPayload(webhookId, project.Id),
                    new EnqueueOptions
                    {
                        DedupeKey = string.Create(CultureInfo.InvariantCulture, $"webhooks.deliver:{webhookId}:sweep:{round}"),
                        OrganizationId = project.OrganizationId,
                        ProjectId = project.Id,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (queued is not null)
                {
                    restarted++;
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (restarted > 0)
        {
            LogRestarted(logger, restarted);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted {Count} webhook delivery lanes with overdue messages")]
    private static partial void LogRestarted(ILogger logger, int count);
}
