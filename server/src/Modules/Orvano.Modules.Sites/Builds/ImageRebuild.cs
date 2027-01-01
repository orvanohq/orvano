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
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Builds;

/// <summary>
/// The <c>sites_restore</c> consumer (spec 0092, AC-18): on <c>instance.restored</c> it queues one
/// <c>sites.restore_images</c> walk, in the consumer's transaction only.
/// </summary>
internal sealed class SitesRestoreConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "sites_restore";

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

            await queue.EnqueueAsync(context.Connection, context.Transaction, SitesJobs.RestoreImages, NoPayload.Value,
                new EnqueueOptions { DedupeKey = $"sites.restore_images:{recorded.Event.Id}" }, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>sites.restore_images</c> (spec 0092, AC-18): for each project, asks the executor whether the image of each Next.js
/// site's ready production and alias deployment exists, and for each missing one marks the deployment
/// (<c>rebuild_queued_at</c>) and queues <c>sites.rebuild_image</c> in one transaction that holds the project. Static
/// deployments have no image. An executor away retries the whole walk; a marked deployment is not asked again.
/// </summary>
internal sealed partial class RestoreSiteImagesJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IExecutorClient executor,
    IJobQueue queue,
    TimeProvider time,
    ILogger<RestoreSiteImagesJob> logger) : IJobHandler<NoPayload>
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
        var stale = new List<SiteDeploymentId>();
        await using (var command = SitesSql.Command("SELECT id FROM sites.deployments WHERE project_id = $1 AND status = 'ready' AND rebuild_queued_at < $2 ORDER BY id",
            connection, transaction, SitesSql.Uuid(project.Id.Value), SitesSql.Time(now - StaleMark)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                stale.Add(SiteDeploymentId.From(reader.GetGuid(0)));
            }
        }

        foreach (var deployment in stale)
        {
            await queue.EnqueueAsync(connection, transaction, SitesJobs.RebuildImage, new RebuildSiteImage(project.Id, deployment),
                new EnqueueOptions { DedupeKey = $"sites.rebuild_image:{deployment}", OrganizationId = project.OrganizationId, ProjectId = project.Id },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var deployments = await ServedAsync(project, cancellationToken).ConfigureAwait(false);
            var queued = 0;
            foreach (var deployment in deployments)
            {
                string? image;
                try
                {
                    image = await executor.FindImageAsync(project.Id.ToString(), deployment.ToString(), cancellationToken).ConfigureAwait(false);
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

                if (image is null && await QueueAsync(project, deployment, cancellationToken).ConfigureAwait(false))
                {
                    queued++;
                }
            }

            if (queued > 0)
            {
                LogQueued(logger, project.Id, queued, deployments.Count);
            }
        }
    }

    // The ready Next.js deployments a production pointer or an open alias names, with no rebuild queued, read while the project is held;
    // a rebuild marked long ago is queued again first.
    private async Task<List<SiteDeploymentId>> ServedAsync(ProjectSummary project, CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        var deployments = new List<SiteDeploymentId>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return deployments;
        }

        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await QueueStaleAsync(connection, transaction, queue, project, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await using (var command = SitesSql.Command("""
            SELECT d.id FROM sites.deployments d
             WHERE d.project_id = $1 AND d.kind = 'nextjs' AND d.status = 'ready' AND d.rebuild_queued_at IS NULL
               AND (EXISTS (SELECT 1 FROM sites.sites s WHERE s.id = d.site_id AND s.production_deployment_id = d.id)
                 OR EXISTS (SELECT 1 FROM sites.aliases a WHERE a.site_id = d.site_id AND a.deployment_id = d.id AND a.closed_at IS NULL))
             ORDER BY d.id
            """, connection, transaction, SitesSql.Uuid(projectId.Value)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                deployments.Add(SiteDeploymentId.From(reader.GetGuid(0)));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deployments;
    }

    // Marks the deployment and queues its rebuild in one transaction; false when the project or the deployment went, or a rebuild is queued.
    private async Task<bool> QueueAsync(ProjectSummary project, SiteDeploymentId deploymentId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await SitesSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
        int marked;
        await using (var command = SitesSql.Command("""
            UPDATE sites.deployments SET rebuild_queued_at = $3
             WHERE id = $1 AND project_id = $2 AND kind = 'nextjs' AND status = 'ready' AND rebuild_queued_at IS NULL
            """, connection, transaction, SitesSql.Uuid(deploymentId.Value), SitesSql.Uuid(project.Id.Value), SitesSql.Time(time.GetUtcNow())))
        {
            marked = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (marked == 1)
        {
            await queue.EnqueueAsync(connection, transaction, SitesJobs.RebuildImage, new RebuildSiteImage(project.Id, deploymentId),
                new EnqueueOptions { DedupeKey = $"sites.rebuild_image:{deploymentId}", OrganizationId = project.OrganizationId, ProjectId = project.Id },
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return marked == 1;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId}: {Queued} of {Served} served Next.js images missing after a restore, rebuilds queued")]
    private static partial void LogQueued(ILogger logger, ProjectId projectId, int queued, int served);

    [LoggerMessage(Level = LogLevel.Information, Message = "The site image check after a restore waits for the executor (project {ProjectId}, {Reason})")]
    private static partial void LogExecutorAway(ILogger logger, ProjectId projectId, string reason);
}

/// <summary>
/// <c>sites.rebuild_image</c> (spec 0092, AC-18): builds a ready Next.js deployment's image again from its kept source tar
/// with the same base image (<see cref="SiteBuildJob.Spec"/>), one build per project at a time (<see cref="SiteBuildGate"/>)
/// and none while another build of the project runs. It records the new image on the deployment under its row lock, clears
/// <c>rebuild_queued_at</c> and writes <c>site_deployment.rebuilt</c> with its audit row; a missing source or a failed build
/// writes the same event with <c>rebuilt: false</c>. No build log line is stored: the original build's log stays.
/// </summary>
internal sealed partial class RebuildSiteImageJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IExecutorClient executor,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SiteFiles files,
    SiteBuildGate gate,
    RouteCache routes,
    IOptions<SitesOptions> options,
    TimeProvider time,
    ILogger<RebuildSiteImageJob> logger) : IJobHandler<RebuildSiteImage>
{
    public async Task HandleAsync(JobContext<RebuildSiteImage> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, deploymentId) = (job.Payload.ProjectId, job.Payload.DeploymentId);
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var target = await ReadAsync(projectId, deploymentId, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return;
        }

        var lastTry = job.Attempt >= SitesJobs.RebuildImage.Options.MaxAttempts;
        if (!gate.TryEnter(projectId))
        {
            Wait(projectId, deploymentId, lastTry, "busy");
            await EndAsync(project, deploymentId, null, null, FunctionBuildFailures.QueueTimeout, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var (imageId, baseImageId, reason) = await BuildAsync(target, lastTry, cancellationToken).ConfigureAwait(false);
            await EndAsync(project, deploymentId, imageId, baseImageId, reason, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(projectId);
        }
    }

    // The deployment with its rebuild still queued, or null when the deployment or its mark is gone.
    private async Task<DeploymentRow?> ReadAsync(ProjectId projectId, SiteDeploymentId deploymentId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var deployment = await DeploymentStore.FindInProjectAsync(connection, transaction, projectId, deploymentId, cancellationToken).ConfigureAwait(false);
        var queued = deployment is not null && await IsQueuedAsync(connection, transaction, deploymentId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return queued ? deployment : null;
    }

    // The image and base image IDs on success, else the failure reason.
    private async Task<(string? ImageId, string? BaseImageId, string? Reason)> BuildAsync(DeploymentRow deployment, bool lastTry, CancellationToken cancellationToken)
    {
        var projectId = deployment.ProjectId;
        if (await RunningAsync(projectId, cancellationToken).ConfigureAwait(false) > 0)
        {
            Wait(projectId, deployment.Id, lastTry, "busy");
            return (null, null, FunctionBuildFailures.QueueTimeout);
        }

        var source = files.OpenSource(projectId, deployment.SiteId, deployment.Id);
        if (source is null)
        {
            return (null, null, FunctionBuildFailures.SourceMissing);
        }

        var spec = SiteBuildJob.Spec(deployment, options.Value.Builds);
        SandboxBuildLine result;
        try
        {
            await using (source.ConfigureAwait(false))
            {
                result = await executor.BuildAsync(spec, source, onStarted: null, onLog: null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ExecutorProblemException problem) when (problem.Problem.Code == SandboxErrors.BuildExists.Code)
        {
            // An earlier try committed the image under this deployment's name: take it.
            var existing = await FindAsync(deployment, lastTry, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return (existing, null, null);
            }

            // That try's build still runs, so there is no image yet.
            Wait(projectId, deployment.Id, lastTry, problem.Problem.Code);
            return (null, null, FunctionBuildFailures.Internal);
        }
        catch (ExecutorProblemException problem) when (SiteBuildJob.IsRetryCode(problem.Problem.Code))
        {
            Wait(projectId, deployment.Id, lastTry, problem.Problem.Code);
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
            Wait(projectId, deployment.Id, lastTry, "executor_unavailable");
            return (null, null, FunctionBuildFailures.ExecutorUnavailable);
        }

        if (result.Status == "succeeded" && result.ImageId is { Length: > 0 } imageId)
        {
            return (imageId, result.BaseImageId, null);
        }

        return (null, null, result.Reason is FunctionBuildFailures.ExitCode or FunctionBuildFailures.Timeout or FunctionBuildFailures.OutOfMemory
            or FunctionBuildFailures.DiskLimit or FunctionBuildFailures.StartFailed ? result.Reason : FunctionBuildFailures.Internal);
    }

    private async Task<string?> FindAsync(DeploymentRow deployment, bool lastTry, CancellationToken cancellationToken)
    {
        try
        {
            return await executor.FindImageAsync(deployment.ProjectId.ToString(), deployment.Id.ToString(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ExecutorUnavailableException or ExecutorProblemException)
        {
            Wait(deployment.ProjectId, deployment.Id, lastTry, "executor_unavailable");
            return null;
        }
    }

    // The project's builds running now, counted under the project's build lock.
    private async Task<long> RunningAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await SitesSql.LockBuildsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var running = await DeploymentStore.CountActiveAsync(connection, transaction, projectId, buildingOnly: true, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return running;
    }

    // A wait that may pass: retry in 20 seconds; on the last try it returns, and the caller ends the rebuild as failed.
    private void Wait(ProjectId projectId, SiteDeploymentId deploymentId, bool lastTry, string code)
    {
        if (!lastTry)
        {
            LogWaiting(logger, projectId, deploymentId, code);
            throw new JobRetryException(SiteBuildJob.RetryDelay);
        }
    }

    // Records the outcome under the deployment row lock: the new image, the mark cleared, site_deployment.rebuilt and its audit row.
    private async Task EndAsync(ProjectSummary project, SiteDeploymentId deploymentId, string? imageId, string? baseImageId, string? reason,
        CancellationToken cancellationToken)
    {
        var projectId = project.Id;
        var site = "";
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var held = await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var deployment = held
                ? await DeploymentStore.FindInProjectAsync(connection, transaction, projectId, deploymentId, cancellationToken, "FOR UPDATE").ConfigureAwait(false)
                : null;
            if (deployment is null || !await IsQueuedAsync(connection, transaction, deploymentId, cancellationToken).ConfigureAwait(false))
            {
                // The deployment went (or another try ended it) while this one built: its image goes too.
                if (imageId is not null && held)
                {
                    await queue.EnqueueAsync(connection, transaction, SitesJobs.DeleteImages, new DeleteSiteImages(projectId, [deploymentId]),
                        new EnqueueOptions { OrganizationId = project.OrganizationId, ProjectId = projectId }, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var now = time.GetUtcNow();
            await using (var update = SitesSql.Command("""
                UPDATE sites.deployments SET image_id = coalesce($2, image_id), base_image_id = coalesce($3, base_image_id), rebuild_queued_at = NULL
                 WHERE id = $1
                """, connection, transaction, SitesSql.Uuid(deploymentId.Value), SitesSql.Text(imageId), SitesSql.Text(baseImageId)))
            {
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var name = SitesSql.Command("SELECT name FROM sites.sites WHERE id = $1", connection, transaction, SitesSql.Uuid(deployment.SiteId.Value)))
            {
                site = (string?)await name.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? "";
            }

            var rebuilt = imageId is not null;
            await outbox.WriteAsync(connection, transaction, SiteDeploymentRebuilt.Definition, project.OrganizationId, projectId, null,
                new SiteDeploymentRebuilt(deployment.SiteId, site, deploymentId, rebuilt, rebuilt ? null : reason), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(SiteDeploymentRebuilt.Type, "site_deployment", deploymentId.ToString(),
                AuditDiff.Of([("rebuild", "queued")], [("rebuilt", rebuilt), ("failure_reason", rebuilt ? null : reason)]),
                project.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            LogEnded(logger, projectId, deploymentId, rebuilt, reason);
        }

        // The route cache holds the old image ID.
        routes.Forget(site);
    }

    private static async Task<bool> IsQueuedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteDeploymentId deploymentId,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT rebuild_queued_at IS NOT NULL FROM sites.deployments WHERE id = $1", connection, transaction,
            SitesSql.Uuid(deploymentId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Image rebuild of site deployment {DeploymentId} in project {ProjectId} waits ({Code})")]
    private static partial void LogWaiting(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Image rebuild of site deployment {DeploymentId} in project {ProjectId}: rebuilt {Rebuilt} {Reason}")]
    private static partial void LogEnded(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, bool rebuilt, string? reason);
}
