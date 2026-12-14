using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Usage.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Cleanup;

/// <summary>
/// <c>usage_projects</c> (spec 0084, AC-9): for <c>project.deleted</c>, queues <c>usage.forget_project</c>. Database work
/// only, safe to repeat through the job's dedupe key.
/// </summary>
internal sealed class UsageConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "usage_projects";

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
            await queue.EnqueueAsync(context.Connection, context.Transaction, UsageJobs.ForgetProject, new UsageProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"usage.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>usage.forget_project</c> (spec 0084, AC-9): deletes the deleted project's <c>usage.hours</c> and <c>usage.gauges</c>
/// rows under its wall, in one transaction. No event (AC-21); no hold, which would answer gone.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<UsageProjectRef>
{
    public async Task HandleAsync(JobContext<UsageProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await UsageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var deleted = 0;
        foreach (var sql in (string[])["DELETE FROM usage.hours WHERE project_id = $1", "DELETE FROM usage.gauges WHERE project_id = $1"])
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.Add(UsageSql.Uuid(projectId.Value));
            deleted += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, deleted);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Count} usage rows")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int count);
}

/// <summary>
/// <c>usage.trim</c> (spec 0084, AC-9): daily, deletes every project's hour rows older than <c>Usage:Retention</c>, one
/// project at a time under its wall with one statement each. No event (AC-21).
/// </summary>
internal sealed partial class TrimJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<UsageOptions> options,
    TimeProvider time,
    ILogger<TrimJob> logger) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutoff = UsageSql.HourOf(time.GetUtcNow() - options.Value.Retention);
        var total = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await UsageSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand("DELETE FROM usage.hours WHERE project_id = $1 AND hour < $2", connection, transaction))
            {
                command.Parameters.Add(UsageSql.Uuid(project.Id.Value));
                command.Parameters.Add(UsageSql.Time(cutoff));
                total += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LogTrimmed(logger, total);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} usage hour rows")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
