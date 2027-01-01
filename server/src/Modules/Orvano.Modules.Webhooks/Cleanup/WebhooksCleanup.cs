using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Cleanup;

/// <summary>
/// <c>webhooks.forget_project</c> (spec 0057, AC-21): deletes a deleted project's endpoints, and with them its messages,
/// in one transaction under its wall. No event. It does not hold the project: the project is already gone.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<WebhookProjectRef>
{
    public async Task HandleAsync(JobContext<WebhookProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var deleted = await WebhookStore.DeleteProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, deleted);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Count} webhooks and their messages")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int count);
}

/// <summary>
/// <c>webhooks.messages.trim</c> (spec 0057, AC-21; spec 0058, AC-5, AC-8): hourly, for each project under its wall,
/// ends an open message whose next try is overdue by an hour and not in flight <c>failed</c> with <c>internal</c>, then
/// deletes final messages that ended longer ago than <c>Webhooks:Messages:Retention</c>, with their attempts, in
/// batches. An open message is never deleted. No event, no audit row (AC-22).
/// </summary>
internal sealed partial class TrimMessagesJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<WebhooksOptions> options,
    WebhooksMetrics metrics,
    TimeProvider time,
    ILogger<TrimMessagesJob> logger) : IJobHandler<NoPayload>
{
    /// <summary>How long an open message's next try may be overdue before the trim ends it.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var cutOff = now - options.Value.Messages.Retention;
        var (trimmed, swept) = (0, 0);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await WebhooksSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                var stale = await MessageStore.SweepOverdueAsync(connection, transaction, project.Id, now - StaleAfter, now, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                swept += stale;
                for (var i = 0; i < stale; i++)
                {
                    metrics.Finished(DeliveryOutcome.Internal);
                }
            }

            int deleted;
            do
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await WebhooksSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                deleted = await MessageStore.TrimBatchAsync(connection, transaction, project.Id, cutOff, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                trimmed += deleted;
            }
            while (deleted == MessageStore.TrimBatchSize);
        }

        LogTrimmed(logger, trimmed, swept);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} old webhook messages and ended {Stale} overdue ones")]
    private static partial void LogTrimmed(ILogger logger, int count, int stale);
}
