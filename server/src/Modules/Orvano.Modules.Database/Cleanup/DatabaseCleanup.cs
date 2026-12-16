using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Cleanup;

/// <summary>The payload of <c>db.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record DbProjectRef(ProjectId ProjectId);

/// <summary>The JSON metadata of the Database module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DbProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class DatabaseJsonContext : JsonSerializerContext;

/// <summary>The Database module's job kinds (spec 0028, AC-17, AC-18).</summary>
internal static class DatabaseJobs
{
    /// <summary>Daily at 03:40 UTC.</summary>
    public const string TrimCron = "40 3 * * *";

    /// <summary>How long after expiry a planned migration is kept.</summary>
    public static readonly TimeSpan TrimAfter = TimeSpan.FromDays(7);

    public static readonly JobDefinition<DbProjectRef> ForgetProject =
        new("db.forget_project", DatabaseJsonContext.Default.DbProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> TrimMigrations =
        new("db.migrations.trim", DatabaseJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>db_projects</c> (spec 0028, AC-17): queues <c>db.forget_project</c> when <c>project.deleted</c> arrives, in the
/// consumer's transaction. Database work only, safe to repeat (one job per project, by dedupe key).
/// </summary>
internal sealed class DbProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "db_projects";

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
            await queue.EnqueueAsync(context.Connection, context.Transaction, DatabaseJobs.ForgetProject, new DbProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"db.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>db.forget_project</c>: deletes a deleted project's <c>db_meta</c> rows (its databases, schema documents and
/// migrations, spec 0094) in one transaction under its wall. No event. The schemas themselves were dropped by the
/// Projects module. It does not hold the project: it is already gone.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<DbProjectRef>
{
    public async Task HandleAsync(JobContext<DbProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var migrations = await MigrationStore.DeleteProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await SchemaStore.DeleteProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await Databases.DatabaseStore.DeleteProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, migrations);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: its databases, schema documents and {Migrations} migrations")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int migrations);
}

/// <summary>
/// <c>db.migrations.trim</c> (spec 0028, AC-18): daily, for each project under its wall, deletes planned migrations that
/// expired more than 7 days ago, 1,000 at a time. Applied migrations stay. No event: a named exception to the outbox rule.
/// </summary>
internal sealed partial class TrimMigrationsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    DatabaseMetrics metrics,
    TimeProvider time,
    ILogger<TrimMigrationsJob> logger) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutOff = time.GetUtcNow() - DatabaseJobs.TrimAfter;
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            int deleted;
            do
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await DbMetaSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                deleted = await MigrationStore.TrimBatchAsync(connection, transaction, project.Id, cutOff, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                trimmed += deleted;
            }
            while (deleted == MigrationStore.TrimBatchSize);
        }

        if (trimmed > 0)
        {
            metrics.Counted("trimmed", trimmed);
        }

        LogTrimmed(logger, trimmed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} expired migration plans")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
