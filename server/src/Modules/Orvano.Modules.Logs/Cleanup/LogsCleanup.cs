using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Cleanup;

/// <summary>
/// <c>logs</c> (spec 0065, AC-11): for <c>project.deleted</c>, queues <c>logs.forget_project</c>. Database work only,
/// safe to repeat through the job's dedupe key.
/// </summary>
internal sealed class LogsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "logs";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, LogJobs.ForgetProject, new LogsProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"logs.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>logs.forget_project</c> (spec 0065, AC-11): deletes the project's entries under its wall in batches of
/// <see cref="BatchSize"/> rows chosen by their <c>(at, seq)</c> keys, one short transaction each, until none are left.
/// No event. Entries a late flush writes afterwards leave with their partition.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<LogsProjectRef>
{
    public const int BatchSize = 10_000;

    private const string DeleteBatch =
        """
        DELETE FROM logs.entries e
        USING (SELECT at, seq FROM logs.entries WHERE project_id = $1 ORDER BY at, seq LIMIT $2) d
        WHERE e.project_id = $1 AND e.at = d.at AND e.seq = d.seq
        """;

    public async Task HandleAsync(JobContext<LogsProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        var total = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        int deleted;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await LogsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand(DeleteBatch, connection, transaction))
            {
                command.Parameters.Add(LogsSql.Uuid(projectId.Value));
                command.Parameters.Add(LogsSql.Integer(BatchSize));
                deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted > 0);

        LogForgot(logger, projectId, total);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Count} log entries")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int count);
}

/// <summary><c>logs.partitions</c> (spec 0065, AC-10): hourly, ensure the coming days' partitions and drop the expired ones.</summary>
internal sealed class PartitionsJob(LogPartitions partitions) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        await partitions.EnsureAsync(cancellationToken).ConfigureAwait(false);
        await partitions.DropExpiredAsync(cancellationToken).ConfigureAwait(false);
    }
}
