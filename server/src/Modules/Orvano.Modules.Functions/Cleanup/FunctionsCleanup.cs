using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Scheduling;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Triggers;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Cleanup;

/// <summary>
/// <c>functions.delete_images</c> (spec 0055, AC-13): removes builds' images from the executor, which answers <c>204</c>
/// when there is nothing. Retries while the executor is away; changes no row.
/// </summary>
internal sealed partial class DeleteImagesJob(IExecutorClient executor, ILogger<DeleteImagesJob> logger) : IJobHandler<DeleteImages>
{
    public async Task HandleAsync(JobContext<DeleteImages> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        foreach (var build in payload.Builds)
        {
            try
            {
                await executor.DeleteImageAsync(payload.ProjectId.ToString(), build.ToString(), cancellationToken).ConfigureAwait(false);
            }
            catch (ExecutorUnavailableException exception)
            {
                LogAway(logger, payload.ProjectId, build, exception.Message);
                throw new JobRetryException(TimeSpan.FromSeconds(30));
            }
            catch (ExecutorProblemException exception) when (exception.Problem.Code == Wire.Sandbox.SandboxErrors.ImageNotFound.Code)
            {
                // Already gone.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Image of build {BuildId} in project {ProjectId} waits for the executor: {Reason}")]
    private static partial void LogAway(ILogger logger, ProjectId projectId, BuildId buildId, string reason);
}

/// <summary>On <c>project.deleted</c>, queues <c>functions.forget_project</c> (spec 0055, AC-13).</summary>
internal sealed class FunctionsProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "functions_projects";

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
            await queue.EnqueueAsync(context.Connection, context.Transaction, FunctionsJobs.ForgetProject, new FunctionsProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"functions.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>functions.forget_project</c> (spec 0055, AC-13): deletes a deleted project's trigger schedules (spec 0064), functions, builds and logs, its source
/// folder, and asks the executor to remove every container, image and network of the project. The rows and the folder go
/// only while it holds the backup fence shared (spec 0092, AC-5); while a backup holds it, the job tries again in 5 minutes.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, SourceFiles sources, IExecutorClient executor, IScheduler scheduler,
    IBackupFence backupFence, ILogger<ForgetProjectJob> logger)
    : IJobHandler<FunctionsProjectRef>
{
    public async Task HandleAsync(JobContext<FunctionsProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using (var fence = await backupFence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(IBackupFence.RetryDelay))
        {
            await ForgetFilesAsync(projectId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await executor.ForgetProjectAsync(projectId.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (ExecutorUnavailableException exception)
        {
            LogAway(logger, projectId, exception.Message);
            throw new JobRetryException(TimeSpan.FromSeconds(30));
        }
    }

    private async Task ForgetFilesAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        int functions;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

            // Spec 0064, AC-17: the cron triggers' schedules first; the triggers and firings go with their functions.
            await TriggerSchedules.DeleteAsync(scheduler, connection, transaction,
                await TriggerStore.CronIdsAsync(connection, transaction, projectId, null, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await using (var delete = FunctionsSql.Command("DELETE FROM functions.functions WHERE project_id = $1", connection, transaction, FunctionsSql.Uuid(projectId.Value)))
            {
                functions = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Spec 0060: the deployments went with their functions; the secrets are the project's own.
            await using (var delete = FunctionsSql.Command("DELETE FROM functions.secrets WHERE project_id = $1", connection, transaction, FunctionsSql.Uuid(projectId.Value)))
            {
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        sources.DeleteProject(projectId);
        LogForgot(logger, projectId, functions);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot the functions of project {ProjectId}: {Functions} functions")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int functions);

    [LoggerMessage(Level = LogLevel.Information, Message = "The executor objects of project {ProjectId} wait for the executor: {Reason}")]
    private static partial void LogAway(ILogger logger, ProjectId projectId, string reason);
}

/// <summary>
/// The daily <c>functions.builds.trim</c> (spec 0055, AC-13): per project, deletes failed and canceled builds older than
/// <c>KeepFinished</c>, fails with <c>interrupted</c> any build still active past <c>Timeout</c> plus <c>QueueTimeout</c>
/// plus 1 hour, and removes source files with no active or succeeded build older than 1 day (a succeeded build keeps its source for
/// an image rebuild after a restore, spec 0092, AC-18). It queues again a rebuild whose mark outlived its job.
/// </summary>
internal sealed partial class TrimJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SourceFiles sources,
    IOptions<FunctionsOptions> options,
    TimeProvider time,
    ILogger<TrimJob> logger) : IJobHandler<NoPayload>
{
    public static readonly TimeSpan OrphanAge = TimeSpan.FromDays(1);

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var settings = options.Value.Builds;
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var now = time.GetUtcNow();
            var (deleted, failed) = (0, 0);
            var active = new HashSet<Guid>();
            await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                await FunctionsSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                await using (var delete = FunctionsSql.Command(
                    "DELETE FROM functions.builds WHERE project_id = $1 AND status IN ('failed', 'canceled') AND finished_at < $2",
                    connection, transaction, FunctionsSql.Uuid(project.Id.Value), FunctionsSql.Time(now - settings.KeepFinished)))
                {
                    deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var stale = new List<(BuildRow Build, string Function)>();
                await using (var read = FunctionsSql.Command($"""
                    SELECT {BuildStore.Columns}, f.name FROM functions.builds b JOIN functions.functions f ON f.id = b.function_id
                     WHERE b.project_id = $1 AND b.status IN ('queued', 'building') AND b.created_at < $2 ORDER BY b.id FOR UPDATE OF b
                    """, connection, transaction, FunctionsSql.Uuid(project.Id.Value), FunctionsSql.Time(now - settings.Timeout - settings.QueueTimeout - TimeSpan.FromHours(1))))
                await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        stale.Add((BuildStore.Read(reader), reader.GetString(BuildStore.ColumnCount)));
                    }
                }

                foreach (var (build, function) in stale)
                {
                    await BuildStore.FinishAsync(connection, transaction, build.Id, build.Status, BuildStatus.Failed, FunctionBuildFailures.Interrupted, null, null, null, now,
                        cancellationToken).ConfigureAwait(false);
                    var ended = await BuildLogs.AppendAsync(connection, transaction, build, [new PendingLine(FunctionBuildLogSource.System, "build interrupted")],
                        settings.MaxLogBytes, now, cancellationToken).ConfigureAwait(false);
                    ended = ended with { Status = BuildStatus.Failed, FailureReason = FunctionBuildFailures.Interrupted, FinishedAt = now };
                    await BuildStore.WriteEventAsync(outbox, audit, connection, transaction, FunctionBuildChanged.Failed, project.OrganizationId, ended, function, build.Status,
                        now, cancellationToken).ConfigureAwait(false);
                    failed++;
                }

                if (stale.Count > 0)
                {
                    await queue.EnqueueAsync(connection, transaction, FunctionsJobs.DeleteImages, new DeleteImages(project.Id, [.. stale.Select(s => s.Build.Id)]),
                        new EnqueueOptions { OrganizationId = project.OrganizationId, ProjectId = project.Id, RunAt = now + FunctionsJobs.ImageRemovalDelay },
                        cancellationToken).ConfigureAwait(false);
                }

                await RestoreImagesJob.QueueStaleAsync(connection, transaction, queue, project, now, cancellationToken).ConfigureAwait(false);
                await using (var read = FunctionsSql.Command("SELECT id FROM functions.builds WHERE project_id = $1 AND status IN ('queued', 'building', 'succeeded')",
                    connection, transaction, FunctionsSql.Uuid(project.Id.Value)))
                await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        active.Add(reader.GetGuid(0));
                    }
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var orphans = DeleteOrphans(project.Id, active, now);
            if (deleted + failed + orphans > 0)
            {
                LogTrimmed(logger, project.Id, deleted, failed, orphans);
            }
        }

        // Unpack leftovers of a process that died mid upload.
        if (Directory.Exists(sources.Temp))
        {
            foreach (var file in Directory.EnumerateFiles(sources.Temp))
            {
                if (time.GetUtcNow() - File.GetLastWriteTimeUtc(file) > OrphanAge)
                {
                    SourceFiles.TryDelete(file);
                }
            }
        }
    }

    /// <summary>Source files of the project with no active or succeeded build, older than a day.</summary>
    private int DeleteOrphans(ProjectId projectId, HashSet<Guid> active, DateTimeOffset now)
    {
        var folder = sources.ProjectFolder(projectId);
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.tar"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (Guid.TryParseExact(name, "N", out var id) && active.Contains(id))
            {
                continue;
            }

            if (now - File.GetLastWriteTimeUtc(file) > OrphanAge)
            {
                SourceFiles.TryDelete(file);
                removed++;
            }
        }

        return removed;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed project {ProjectId}: {Deleted} old builds, {Failed} stale builds failed, {Orphans} source files")]
    private static partial void LogTrimmed(ILogger logger, ProjectId projectId, int deleted, int failed, int orphans);
}
