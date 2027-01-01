using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// The <c>functions_restore</c> consumer (spec 0092, AC-18): on <c>instance.restored</c> it queues one
/// <c>functions.restore_images</c> walk, in the consumer's transaction only.
/// </summary>
internal sealed class FunctionsRestoreConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "functions_restore";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [InstanceRestored.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != InstanceRestored.Type)
            {
                continue;
            }

            await queue.EnqueueAsync(context.Connection, context.Transaction, FunctionsJobs.RestoreImages, NoPayload.Value,
                new EnqueueOptions { DedupeKey = $"functions.restore_images:{recorded.Event.Id}" }, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>functions.restore_images</c> (spec 0092, AC-18): for each project, asks the executor whether each active deployment's
/// image exists, and for each missing one marks its build (<c>rebuild_queued_at</c>) and queues <c>functions.rebuild_image</c>
/// in one transaction that holds the project. An executor away retries the whole walk; a marked build is not asked again.
/// </summary>
internal sealed partial class RestoreImagesJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IExecutorClient executor,
    IJobQueue queue,
    TimeProvider time,
    ILogger<RestoreImagesJob> logger) : IJobHandler<NoPayload>
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>A rebuild still marked after this long is queued again, by this walk and by the daily cleanup.</summary>
    public static readonly TimeSpan StaleMark = TimeSpan.FromDays(1);

    /// <summary>
    /// Queues again each rebuild marked over <see cref="StaleMark"/> ago whose job is gone: a mark left behind would answer
    /// <c>503</c> as long as it stands. One whose job still waits keeps it (the same dedupe key). The caller holds the project
    /// and set its wall.
    /// </summary>
    public static async Task QueueStaleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IJobQueue queue, ProjectSummary project,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stale = new List<BuildId>();
        await using (var command = FunctionsSql.Command("SELECT id FROM functions.builds WHERE project_id = $1 AND status = 'succeeded' AND rebuild_queued_at < $2 ORDER BY id",
            connection, transaction, FunctionsSql.Uuid(project.Id.Value), FunctionsSql.Time(now - StaleMark)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stale.Add(BuildId.From(reader.GetGuid(0)));
            }
        }

        foreach (var build in stale)
        {
            await queue.EnqueueAsync(connection, transaction, FunctionsJobs.RebuildImage, new RebuildImage(project.Id, build),
                new EnqueueOptions { DedupeKey = $"functions.rebuild_image:{build}", OrganizationId = project.OrganizationId, ProjectId = project.Id },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var builds = await ActiveBuildsAsync(project, cancellationToken).ConfigureAwait(false);
            var queued = 0;
            foreach (var build in builds)
            {
                string? image;
                try
                {
                    image = await executor.FindImageAsync(project.Id.ToString(), build.ToString(), cancellationToken).ConfigureAwait(false);
                }
                catch (ExecutorUnavailableException)
                {
                    LogExecutorAway(logger, project.Id, "unavailable");
                    throw new JobRetryException(RetryDelay);
                }
                catch (ExecutorProblemException problem)
                {
                    LogExecutorAway(logger, project.Id, problem.Problem.Code);
                    throw new JobRetryException(RetryDelay);
                }

                if (image is null && await QueueAsync(project, build, cancellationToken).ConfigureAwait(false))
                {
                    queued++;
                }
            }

            if (queued > 0)
            {
                LogQueued(logger, project.Id, queued, builds.Count);
            }
        }
    }

    // The builds of the project's active deployments that have no rebuild queued, read while the project is held;
    // a rebuild marked long ago is queued again first.
    private async Task<List<BuildId>> ActiveBuildsAsync(ProjectSummary project, CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        var builds = new List<BuildId>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return builds;
        }

        await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await QueueStaleAsync(connection, transaction, queue, project, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await using (var command = FunctionsSql.Command("""
            SELECT b.id FROM functions.deployments d JOIN functions.builds b ON b.id = d.build_id
             WHERE d.project_id = $1 AND d.active AND b.status = 'succeeded' AND b.rebuild_queued_at IS NULL
             ORDER BY b.id
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                builds.Add(BuildId.From(reader.GetGuid(0)));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return builds;
    }

    // Marks the build and queues its rebuild in one transaction; false when the project or the build went, or a rebuild is queued.
    private async Task<bool> QueueAsync(ProjectSummary project, BuildId buildId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await FunctionsSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
        int marked;
        await using (var command = FunctionsSql.Command("""
            UPDATE functions.builds SET rebuild_queued_at = $3
             WHERE id = $1 AND project_id = $2 AND status = 'succeeded' AND rebuild_queued_at IS NULL
            """, connection, transaction, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Uuid(project.Id.Value), FunctionsSql.Time(time.GetUtcNow())))
        {
            marked = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (marked == 1)
        {
            await queue.EnqueueAsync(connection, transaction, FunctionsJobs.RebuildImage, new RebuildImage(project.Id, buildId),
                new EnqueueOptions { DedupeKey = $"functions.rebuild_image:{buildId}", OrganizationId = project.OrganizationId, ProjectId = project.Id },
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return marked == 1;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId}: {Queued} of {Active} active function images missing after a restore, rebuilds queued")]
    private static partial void LogQueued(ILogger logger, ProjectId projectId, int queued, int active);

    [LoggerMessage(Level = LogLevel.Information, Message = "The function image check after a restore waits for the executor (project {ProjectId}, {Reason})")]
    private static partial void LogExecutorAway(ILogger logger, ProjectId projectId, string reason);
}

/// <summary>
/// <c>functions.rebuild_image</c> (spec 0092, AC-18): builds a succeeded build's image again from its kept source with the
/// same runtime and base image (<see cref="BuildJob.Spec"/>), one build per project at a time (<see cref="BuildGate"/>) and
/// none while another build of the project runs. It records the new image on the build under the build row lock, clears
/// <c>rebuild_queued_at</c> and writes <c>function_build.rebuilt</c> with its audit row; a missing source or a failed build
/// writes the same event with <c>rebuilt: false</c>. No build log line is stored: the original build's log stays.
/// </summary>
internal sealed partial class RebuildImageJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IExecutorClient executor,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SourceFiles sources,
    BuildGate gate,
    IOptions<FunctionsOptions> options,
    TimeProvider time,
    ILogger<RebuildImageJob> logger) : IJobHandler<RebuildImage>
{
    public async Task HandleAsync(JobContext<RebuildImage> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, buildId) = (job.Payload.ProjectId, job.Payload.BuildId);
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var target = await ReadAsync(projectId, buildId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return;
        }

        var lastTry = job.Attempt >= FunctionsJobs.RebuildImage.Options.MaxAttempts;
        if (!gate.TryEnter(projectId))
        {
            Wait(projectId, buildId, lastTry, "busy");
            await EndAsync(project, buildId, null, null, FunctionBuildFailures.QueueTimeout, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var (imageId, baseImageId, reason) = await BuildAsync(project, target, lastTry, cancellationToken).ConfigureAwait(false);
            await EndAsync(project, buildId, imageId, baseImageId, reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(projectId);
        }
    }

    // The build with its rebuild still queued, or null when the build or its mark is gone.
    private async Task<BuildRow?> ReadAsync(ProjectId projectId, BuildId buildId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var build = await BuildStore.FindAsync(connection, transaction, projectId, buildId, null, cancellationToken).ConfigureAwait(false);
        var queued = build is not null && await IsQueuedAsync(connection, transaction, buildId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return queued ? build : null;
    }

    // The image and base image IDs on success, else the failure reason.
    private async Task<(string? ImageId, string? BaseImageId, string? Reason)> BuildAsync(ProjectSummary project, BuildRow build, bool lastTry,
        CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        if (await RunningAsync(projectId, cancellationToken).ConfigureAwait(false) > 0)
        {
            Wait(projectId, build.Id, lastTry, "busy");
            return (null, null, FunctionBuildFailures.QueueTimeout);
        }

        var path = sources.PathOf(projectId, build.Id);
        if (!File.Exists(path))
        {
            return (null, null, FunctionBuildFailures.SourceMissing);
        }

        if (FunctionRuntimes.Find(build.Runtime) is not { } runtime)
        {
            return (null, null, FunctionBuildFailures.RuntimeUnavailable);
        }

        var spec = BuildJob.Spec(build, runtime, options.Value.Builds);
        SandboxBuildLine result;
        try
        {
            var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            await using (source.ConfigureAwait(false))
            {
                result = await executor.BuildAsync(spec, source, onStarted: null, onLog: null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ExecutorProblemException problem) when (problem.Problem.Code == SandboxErrors.BuildExists.Code)
        {
            // An earlier try committed the image under this build's name: take it.
            var existing = await FindAsync(build, lastTry, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return (existing, null, null);
            }

            // That try's build still runs, so there is no image yet.
            Wait(projectId, build.Id, lastTry, problem.Problem.Code);
            return (null, null, FunctionBuildFailures.Internal);
        }
        catch (ExecutorProblemException problem) when (BuildJob.IsRetryCode(problem.Problem.Code))
        {
            Wait(projectId, build.Id, lastTry, problem.Problem.Code);
            return (null, null, FunctionBuildFailures.ExecutorUnavailable);
        }
        catch (ExecutorProblemException problem)
        {
            return (null, null, problem.Problem.Code == SandboxErrors.SourceInvalid.Code ? FunctionBuildFailures.SourceInvalid
                : problem.Problem.Code == SandboxErrors.SourceTooLarge.Code ? FunctionBuildFailures.SourceTooLarge
                : problem.Problem.Code == SandboxErrors.BaseImageNotAllowed.Code ? FunctionBuildFailures.RuntimeUnavailable
                : FunctionBuildFailures.Internal);
        }
        catch (Exception exception) when (exception is ExecutorUnavailableException or IOException or HttpRequestException)
        {
            Wait(projectId, build.Id, lastTry, "executor_unavailable");
            return (null, null, FunctionBuildFailures.ExecutorUnavailable);
        }

        if (result.Status == "succeeded" && result.ImageId is { Length: > 0 } imageId)
        {
            return (imageId, result.BaseImageId, null);
        }

        return (null, null, result.Reason is FunctionBuildFailures.ExitCode or FunctionBuildFailures.Timeout or FunctionBuildFailures.OutOfMemory
            or FunctionBuildFailures.DiskLimit or FunctionBuildFailures.StartFailed ? result.Reason : FunctionBuildFailures.Internal);
    }

    private async Task<string?> FindAsync(BuildRow build, bool lastTry, CancellationToken cancellationToken)
    {
        try
        {
            return await executor.FindImageAsync(build.ProjectId.ToString(), build.Id.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ExecutorUnavailableException or ExecutorProblemException)
        {
            Wait(build.ProjectId, build.Id, lastTry, "executor_unavailable");
            return null;
        }
    }

    // The project's builds running now, counted under the project's build lock.
    private async Task<long> RunningAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await FunctionsSql.LockBuildsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var running = await BuildStore.CountActiveAsync(connection, transaction, projectId, buildingOnly: true, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return running;
    }

    // A wait that may pass: retry in 20 seconds; on the last try it returns, and the caller ends the rebuild as failed.
    private void Wait(ProjectId projectId, BuildId buildId, bool lastTry, string code)
    {
        if (!lastTry)
        {
            LogWaiting(logger, projectId, buildId, code);
            throw new JobRetryException(BuildJob.RetryDelay);
        }
    }

    // Records the outcome under the build row lock: the new image, the mark cleared, function_build.rebuilt and its audit row.
    private async Task EndAsync(ProjectSummary project, BuildId buildId, string? imageId, string? baseImageId, string? reason, CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var held = await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var build = held ? await BuildStore.FindAsync(connection, transaction, projectId, buildId, null, cancellationToken, "FOR UPDATE OF b").ConfigureAwait(false) : null;
        if (build is null || !await IsQueuedAsync(connection, transaction, buildId, cancellationToken).ConfigureAwait(false))
        {
            // The build went (or another try ended it) while this one built: its image goes too.
            if (imageId is not null && held)
            {
                await queue.EnqueueAsync(connection, transaction, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [buildId]),
                    new EnqueueOptions { OrganizationId = project.OrganizationId, ProjectId = projectId, RunAt = time.GetUtcNow() + FunctionsJobs.ImageRemovalDelay },
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        await using (var update = FunctionsSql.Command("""
            UPDATE functions.builds SET image_id = COALESCE($2, image_id), base_image_id = COALESCE($3, base_image_id), rebuild_queued_at = NULL
             WHERE id = $1
            """, connection, transaction, FunctionsSql.Uuid(buildId.Value), FunctionsSql.Text(imageId), FunctionsSql.Text(baseImageId)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string function;
        await using (var name = FunctionsSql.Command("SELECT name FROM functions.functions WHERE id = $1", connection, transaction, FunctionsSql.Uuid(build.FunctionId.Value)))
        {
            function = (string?)await name.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? "";
        }

        var rebuilt = imageId is not null;
        await outbox.WriteAsync(connection, transaction, FunctionBuildRebuilt.Definition, project.OrganizationId, projectId, null,
            new FunctionBuildRebuilt(buildId, build.FunctionId, function, rebuilt, rebuilt ? null : reason), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(FunctionBuildRebuilt.Type, "function_build", buildId.ToString(),
            AuditDiff.Of([("rebuild", "queued")], [("rebuilt", rebuilt), ("failure_reason", rebuilt ? null : reason)]),
            project.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogEnded(logger, projectId, build.FunctionId, buildId, rebuilt, reason);
    }

    private static async Task<bool> IsQueuedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BuildId buildId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT rebuild_queued_at IS NOT NULL FROM functions.builds WHERE id = $1", connection, transaction,
            FunctionsSql.Uuid(buildId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Image rebuild of build {BuildId} in project {ProjectId} waits ({Code})")]
    private static partial void LogWaiting(ILogger logger, ProjectId projectId, BuildId buildId, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Image rebuild of build {BuildId} of function {FunctionId} in project {ProjectId}: rebuilt {Rebuilt} {Reason}")]
    private static partial void LogEnded(ILogger logger, ProjectId projectId, FunctionId functionId, BuildId buildId, bool rebuilt, string? reason);
}
