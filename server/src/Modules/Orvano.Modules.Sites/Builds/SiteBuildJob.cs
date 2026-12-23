using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.GitHub;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Builds;

/// <summary>Site builds of one project running in this process: at most one at a time (spec 0082, AC-3).</summary>
internal sealed class SiteBuildGate
{
    private readonly Lock _gate = new();
    private readonly HashSet<ProjectId> _running = [];

    public bool TryEnter(ProjectId projectId)
    {
        lock (_gate)
        {
            return _running.Add(projectId);
        }
    }

    public void Leave(ProjectId projectId)
    {
        lock (_gate)
        {
            _running.Remove(projectId);
        }
    }
}

/// <summary>
/// <c>sites.run_build</c> (spec 0082, AC-3, working as spec 0055 AC-7): sends a queued Next.js deployment's stored source
/// tar to the executor's build route on the Node.js 22 image, marks it <c>building</c> at the <c>started</c> line, stores
/// its log through <see cref="SiteBuildLogWriter"/>, and records the result: <c>ready</c> (moving the production pointer
/// when <c>promote_on_ready</c> and expiring images past <c>Sites:Builds:KeepImages</c>) or <c>failed</c>. Refusals before
/// acceptance retry after 20 seconds until the queue timeout. Every event is written by the <c>system</c> actor.
/// </summary>
internal sealed partial class SiteBuildJob(
    SitesDbContext db,
    IProjectDirectory projects,
    IExecutorClient executor,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SiteFiles files,
    BuildLogSignals<SiteDeploymentId> signals,
    ITenantLog tenantLog,
    SiteBuildGate gate,
    RouteCache routes,
    PreviewAliases aliases,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    TimeProvider time,
    ILogger<SiteBuildJob> logger) : IJobHandler<RunSiteBuild>
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    private static readonly string[] RetryCodes =
    [
        SandboxErrors.Busy.Code, SandboxErrors.DockerUnavailable.Code, SandboxErrors.RuntimeUnavailable.Code, SandboxErrors.DockerTooOld.Code,
        SandboxErrors.DiskQuotaUnavailable.Code, SandboxErrors.BaseImageUnavailable.Code, SandboxErrors.BuildExists.Code,
    ];

    private IAuditWriter Audit => audit;

    private PreviewAliases Aliases => aliases;

    private SitesDbContext Db => db;

    private IExecutorClient Executor => executor;

    private SiteFiles Files => files;

    private ILogger<SiteBuildJob> Logger => logger;

    private SitesMetrics Metrics => metrics;

    private IOptions<SitesOptions> Options => options;

    private IOutboxWriter Outbox => outbox;

    private IJobQueue Queue => queue;

    private RouteCache Routes => routes;

    private BuildLogSignals<SiteDeploymentId> Signals => signals;

    private TimeProvider Time => time;

    private ITenantLog TenantLog => tenantLog;

    public async Task HandleAsync(JobContext<RunSiteBuild> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, deploymentId) = (job.Payload.ProjectId, job.Payload.DeploymentId);
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var settings = options.Value.Builds;
        await using var writer = new SiteBuildLogWriter(db, projects, signals, time, settings.MaxLogBytes, projectId, deploymentId);
        var run = new Run(this, job, project.OrganizationId, writer);
        var start = await writer.LockedAsync<Start?>(null, async (connection, raw, deployment) =>
        {
            if (deployment is null)
            {
                return null;
            }

            await using var name = SitesSql.Command("SELECT name FROM sites.sites WHERE id = $1", connection, raw, SitesSql.Uuid(deployment.SiteId.Value));
            return new Start(deployment, (string?)await name.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? "");
        }, cancellationToken).ConfigureAwait(false);
        if (start is null || !start.Deployment.IsActive || !start.Deployment.IsNextJs)
        {
            return;
        }

        run.Site = start.Site;
        run.SiteId = start.Deployment.SiteId;
        var deployment = start.Deployment;
        LogPicked(logger, projectId, deploymentId, deployment.Status, job.Attempt);
        if (deployment.Status == SiteDeploymentStates.Building)
        {
            // An earlier try died after the executor accepted the build; its container went with that call.
            await run.FailAsync(SiteDeploymentStates.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!gate.TryEnter(projectId))
        {
            await run.RefusedAsync(busy: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await RunAsync(run, deployment, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(projectId);
        }
    }

    private async Task RunAsync(Run run, DeploymentRow deployment, CancellationToken cancellationToken)
    {
        var writer = run.Writer;
        var projectId = deployment.ProjectId;
        var running = await writer.LockedAsync(null, async (connection, raw, _) =>
        {
            await SitesSql.LockBuildsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            return await DeploymentStore.CountActiveAsync(connection, raw, projectId, buildingOnly: true, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (writer.IsStopped)
        {
            return;
        }

        if (running > 0)
        {
            await run.RefusedAsync(busy: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        var source = files.OpenSource(projectId, deployment.SiteId, deployment.Id);
        if (source is null)
        {
            await run.FailAsync(SiteDeploymentStates.Queued, FunctionBuildFailures.SourceMissing, null, "source missing", cancellationToken).ConfigureAwait(false);
            return;
        }

        var spec = Spec(deployment, options.Value.Builds);

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, writer.Stopped);
        var accepted = false;
        SandboxBuildLine result;
        writer.Start();
        try
        {
            await using (source.ConfigureAwait(false))
            {
                result = await executor.BuildAsync(spec, source,
                    onStarted: async () =>
                    {
                        accepted = await writer.LockedAsync(null, (connection, raw, current) => run.AcceptAsync(connection, raw, current, call.Token), call.Token)
                            .ConfigureAwait(false);
                        if (!accepted)
                        {
                            await call.CancelAsync().ConfigureAwait(false);
                        }
                    },
                    onLog: line =>
                    {
                        writer.Append(line);
                        return Task.CompletedTask;
                    },
                    call.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (writer.IsStopped || (!accepted && call.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
        {
            // The deployment is gone (its site was deleted): the executor stops the build as this call goes.
            await run.QueueImageRemovalAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && accepted)
        {
            using var grace = new CancellationTokenSource(ShutdownGrace);
            await run.FailAsync(SiteDeploymentStates.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", grace.Token).ConfigureAwait(false);
            return;
        }
        catch (ExecutorProblemException problem) when (!accepted)
        {
            await run.ProblemAsync(problem.Problem.Code, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (ExecutorUnavailableException) when (!accepted)
        {
            await run.RefusedAsync(busy: false, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (accepted && exception is ExecutorUnavailableException or ExecutorProblemException or IOException or HttpRequestException)
        {
            LogStreamLost(logger, projectId, deployment.Id, exception);
            await run.FailAsync(SiteDeploymentStates.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", cancellationToken).ConfigureAwait(false);
            return;
        }

        await run.FinishAsync(result, accepted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The executor's build request for a Next.js deployment: the framework's commands, the deployment's own base image and
    /// the instance's build limits. The build job and the image rebuild after a restore (spec 0092, AC-18) both send this.
    /// </summary>
    internal static SandboxBuildRequest Spec(DeploymentRow deployment, SiteBuildOptions settings)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(settings);
        var framework = SiteFrameworks.NextJs;
        return new SandboxBuildRequest(deployment.ProjectId.ToString(), deployment.Id.ToString(), deployment.BaseImage ?? "", framework.BuildCommand,
            framework.StartCommand, new SandboxBuildLimits(settings.MemoryMb, settings.Cpus, (int)settings.Timeout.TotalMilliseconds));
    }

    /// <summary>The executor's refusals before acceptance that may pass with time (spec 0082).</summary>
    internal static bool IsRetryCode(string code) => RetryCodes.Contains(code);

    /// <summary>Writes one build event and its audit row (spec 0082, AC-15): diff the status before and after.</summary>
    internal static async Task WriteEventAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction raw,
        EventDefinition<SiteDeploymentBuildChanged> definition, OrganizationId organizationId, DeploymentRow deployment, string site, string before,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, raw, definition, organizationId, deployment.ProjectId, null, deployment.BuildChanged(site), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(definition.Type, "site_deployment", deployment.Id.ToString(),
            AuditDiff.Of([("status", before)], [("status", deployment.Status), ("failure_reason", deployment.FailureReason)]), organizationId,
            deployment.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Site build {DeploymentId} in project {ProjectId} ({Status}), try {Attempt}")]
    private static partial void LogPicked(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string status, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Site build {DeploymentId} in project {ProjectId} ended {Status} {Reason}")]
    private static partial void LogEnded(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string status, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Site build {DeploymentId} in project {ProjectId} waits: the executor refused it ({Code})")]
    private static partial void LogWaiting(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Site build {DeploymentId} in project {ProjectId} lost its executor stream after it started")]
    private static partial void LogStreamLost(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, Exception exception);

    private sealed record Start(DeploymentRow Deployment, string Site);

    /// <summary>One try's state and its writes.</summary>
    private sealed class Run(SiteBuildJob owner, JobContext<RunSiteBuild> job, OrganizationId organizationId, SiteBuildLogWriter writer)
    {
        public SiteBuildLogWriter Writer => writer;

        public string Site { get; set; } = "";

        public SiteId SiteId { get; set; }

        private ProjectId ProjectId => job.Payload.ProjectId;

        private SiteDeploymentId DeploymentId => job.Payload.DeploymentId;

        /// <summary>The executor's <c>started</c> line: <c>queued</c> to <c>building</c>, or false when it left <c>queued</c>.</summary>
        public async Task<bool> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction raw, DeploymentRow? deployment, CancellationToken cancellationToken)
        {
            if (deployment is not { Status: SiteDeploymentStates.Queued })
            {
                return false;
            }

            var now = owner.Time.GetUtcNow();
            await using (var update = SitesSql.Command("UPDATE sites.deployments SET status = 'building', started_at = $2 WHERE id = $1 AND status = 'queued'",
                connection, raw, SitesSql.Uuid(deployment.Id.Value), SitesSql.Time(now)))
            {
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var started = deployment with { Status = SiteDeploymentStates.Building, StartedAt = now };
            await WriteEventAsync(owner.Outbox, owner.Audit, connection, raw, SiteDeploymentBuildChanged.BuildStarted, organizationId, started, Site,
                SiteDeploymentStates.Queued, now, cancellationToken).ConfigureAwait(false);
            return true;
        }

        /// <summary>A refusal before acceptance that may pass: wait 20 seconds, or fail at the queue timeout or the last try.</summary>
        public async Task RefusedAsync(bool busy, CancellationToken cancellationToken, string code = "busy")
        {
            var settings = owner.Options.Value.Builds;
            var deployment = await Writer.LockedAsync(null, (_, _, current) => Task.FromResult(current), cancellationToken).ConfigureAwait(false);
            if (deployment is not { Status: SiteDeploymentStates.Queued })
            {
                return;
            }

            var now = owner.Time.GetUtcNow();
            var lastTry = job.Attempt >= SitesJobs.RunBuild.Options.MaxAttempts;
            if (now >= deployment.CreatedAt + settings.QueueTimeout || lastTry)
            {
                await FailAsync(SiteDeploymentStates.Queued, busy ? FunctionBuildFailures.QueueTimeout : FunctionBuildFailures.ExecutorUnavailable, null,
                    busy ? "queue timeout" : "executor unavailable", cancellationToken).ConfigureAwait(false);
                return;
            }

            LogWaiting(owner.Logger, ProjectId, DeploymentId, code);
            throw new JobRetryException(RetryDelay);
        }

        /// <summary>The executor's problem before acceptance (spec 0055, AC-7).</summary>
        public async Task ProblemAsync(string code, CancellationToken cancellationToken)
        {
            if (RetryCodes.Contains(code))
            {
                if (code == SandboxErrors.BuildExists.Code && job.Attempt >= 3)
                {
                    try
                    {
                        await owner.Executor.DeleteImageAsync(ProjectId.ToString(), DeploymentId.ToString(), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is ExecutorUnavailableException or ExecutorProblemException)
                    {
                        // The retry tries again.
                    }
                }

                await RefusedAsync(busy: code == SandboxErrors.Busy.Code, cancellationToken, code).ConfigureAwait(false);
                return;
            }

            var (reason, line) = code switch
            {
                _ when code == SandboxErrors.SourceInvalid.Code => (FunctionBuildFailures.SourceInvalid, "the executor refused the source archive"),
                _ when code == SandboxErrors.SourceTooLarge.Code => (FunctionBuildFailures.SourceTooLarge,
                    "the source is larger than the executor's Executor:Builds:MaxSourceMb; Sites:Builds:MaxSourceMb must not exceed it"),
                _ when code == SandboxErrors.BaseImageNotAllowed.Code => (FunctionBuildFailures.RuntimeUnavailable,
                    "the executor does not allow the Node.js 22 runtime image: check Executor:Builds:BaseImages and Executor:Builds:RuntimeRegistry against Functions:Runtimes:Registry"),
                _ when code == SandboxErrors.LimitOutOfRange.Code => (FunctionBuildFailures.Internal,
                    "a build limit is above the executor's maximum: check Sites:Builds:MemoryMb, Sites:Builds:Cpus and Sites:Builds:Timeout against the executor's Builds:MaxMemoryMb, Builds:MaxCpus and Builds:MaxTimeout"),
                _ => (FunctionBuildFailures.Internal, $"the executor refused the build ({code})"),
            };
            await FailAsync(SiteDeploymentStates.Queued, reason, null, line, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The executor's result line.</summary>
        public async Task FinishAsync(SandboxBuildLine result, bool accepted, CancellationToken cancellationToken)
        {
            var expected = accepted ? SiteDeploymentStates.Building : SiteDeploymentStates.Queued;
            if (result.Status == "succeeded" && accepted && result.ImageId is { Length: > 0 } imageId)
            {
                await EndAsync(expected, SiteDeploymentStates.Ready, null, null, imageId, result.BaseImageId, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            var reason = result.Reason is FunctionBuildFailures.ExitCode or FunctionBuildFailures.Timeout or FunctionBuildFailures.OutOfMemory
                or FunctionBuildFailures.DiskLimit or FunctionBuildFailures.StartFailed
                ? result.Reason
                : FunctionBuildFailures.Internal;
            await EndAsync(expected, SiteDeploymentStates.Failed, reason, reason == FunctionBuildFailures.ExitCode ? result.ExitCode : null, null, result.BaseImageId,
                null, cancellationToken).ConfigureAwait(false);
        }

        public Task FailAsync(string expected, string reason, long? exitCode, string line, CancellationToken cancellationToken) =>
            EndAsync(expected, SiteDeploymentStates.Failed, reason, exitCode, null, null, line, cancellationToken);

        /// <summary>Queues the removal of this deployment's image, for a try that lost a race to a site delete.</summary>
        public async Task QueueImageRemovalAsync(CancellationToken cancellationToken)
        {
            await using var transaction = await owner.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = SitesSql.Raw(owner.Db, transaction);
            await QueueRemovalAsync(connection, raw, [DeploymentId], cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            owner.Files.DeleteSource(ProjectId, SiteId, DeploymentId);
        }

        private async Task EndAsync(string expected, string status, string? reason, long? exitCode, string? imageId, string? baseImageId, string? line,
            CancellationToken cancellationToken)
        {
            if (line is not null)
            {
                Writer.AppendSystem(line);
            }

            var promoted = false;
            var ended = await Writer.LockedAsync(SiteId, async (connection, raw, deployment) =>
            {
                if (deployment is null || deployment.Status != expected)
                {
                    if (imageId is not null)
                    {
                        await QueueRemovalAsync(connection, raw, [DeploymentId], cancellationToken).ConfigureAwait(false);
                    }

                    return null;
                }

                var now = owner.Time.GetUtcNow();
                await using (var update = SitesSql.Command("""
                    UPDATE sites.deployments
                       SET status = $3, failure_reason = $4, exit_code = $5, image_id = $6, base_image_id = coalesce($7, base_image_id), finished_at = $8
                     WHERE id = $1 AND status = $2
                    """, connection, raw, SitesSql.Uuid(deployment.Id.Value), SitesSql.Text(expected), SitesSql.Text(status), SitesSql.Text(reason),
                    SitesSql.LongOrNull(exitCode), SitesSql.Text(imageId), SitesSql.Text(baseImageId), SitesSql.Time(now)))
                {
                    if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                    {
                        return null;
                    }
                }

                var final = deployment with
                {
                    Status = status,
                    FailureReason = reason,
                    ExitCode = exitCode,
                    ImageId = imageId,
                    BaseImageId = baseImageId ?? deployment.BaseImageId,
                    FinishedAt = now,
                };
                await WriteEventAsync(owner.Outbox, owner.Audit, connection, raw,
                    status == SiteDeploymentStates.Ready ? SiteDeploymentBuildChanged.Ready : SiteDeploymentBuildChanged.BuildFailed, organizationId, final, Site,
                    expected, now, cancellationToken).ConfigureAwait(false);
                if (status == SiteDeploymentStates.Ready)
                {
                    promoted = await PromoteAndTrimAsync(connection, raw, final, now, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await QueueRemovalAsync(connection, raw, [DeploymentId], cancellationToken).ConfigureAwait(false);
                }

                if (final.Git is { Target: SiteDeploymentSources.Preview } git)
                {
                    // Spec 0087, AC-11: the pull requests of the branch show the build's end.
                    await owner.Aliases.QueueCommentsAsync(connection, raw, organizationId, ProjectId, SiteId, git.Branch, cancellationToken).ConfigureAwait(false);
                }

                return final;
            }, cancellationToken).ConfigureAwait(false);

            if (promoted)
            {
                owner.Routes.Forget(Site);
            }

            if (ended is not null)
            {
                owner.Signals.Pulse(DeploymentId);
                owner.Metrics.BuildEnded(ended.Status, ended.FailureReason,
                    ended.StartedAt is { } s && ended.FinishedAt is { } f ? (f - s).TotalMilliseconds : null);
                LogEnded(owner.Logger, ProjectId, DeploymentId, ended.Status, ended.FailureReason);
                owner.TenantLog.Write(TenantLogEntry.SiteBuildEnded(ProjectId, ended.FinishedAt ?? owner.Time.GetUtcNow(), Site, DeploymentId,
                    ended.Status == SiteDeploymentStates.Ready ? null : ended.FailureReason ?? "failed",
                    ended.StartedAt is { } started && ended.FinishedAt is { } finished ? (long)(finished - started).TotalMilliseconds : null));
            }

            // Spec 0092, AC-18: a ready deployment keeps its source, so its image can be built again after a restore.
            if (ended is { Status: not SiteDeploymentStates.Ready } || (ended is null && Writer.Gone))
            {
                owner.Files.DeleteSource(ProjectId, SiteId, DeploymentId);
            }
        }

        /// <summary>
        /// The ready step under the site row lock (AC-5 and AC-6): moves the production pointer when <c>promote_on_ready</c>
        /// and no newer deployment holds it, then expires the site's ready Next.js deployments past <c>KeepImages</c>
        /// that neither pointer nor an alias names (spec 0087). Answers whether a pointer or an alias moved.
        /// </summary>
        private async Task<bool> PromoteAndTrimAsync(NpgsqlConnection connection, NpgsqlTransaction raw, DeploymentRow ready, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var site = await SiteStore.FindByIdAsync(connection, raw, ProjectId, SiteId, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return false;
            }

            var moved = false;
            if (ready.PromoteOnReady && site.Production != ready.Id && !await NewerHoldsProductionAsync(connection, raw, site, ready, cancellationToken).ConfigureAwait(false))
            {
                var after = site with { Production = ready.Id, Previous = site.Production, UpdatedAt = now };
                await SiteEndpoints.MovePointersAsync(connection, raw, owner.Outbox, owner.Audit, organizationId, site, after, SitePointersMoved.Promoted, now,
                    cancellationToken).ConfigureAwait(false);
                site = after;
                moved = true;
            }

            if (ready.Git is { Target: SiteDeploymentSources.Preview })
            {
                // Spec 0087, AC-8: a GitHub preview moves its branch and pull request aliases once it is ready.
                moved |= await owner.Aliases.MoveAsync(connection, raw, organizationId, site, ready, now, cancellationToken).ConfigureAwait(false);
            }

            var expired = new List<DeploymentRow>();
            await using (var expire = SitesSql.Command("""
                UPDATE sites.deployments d SET status = 'expired'
                 WHERE d.id IN (
                    SELECT x.id FROM sites.deployments x
                     WHERE x.site_id = $1 AND x.kind = 'nextjs' AND x.status = 'ready'
                     ORDER BY x.created_at DESC, x.id DESC OFFSET $2)
                   AND d.id IS DISTINCT FROM $3 AND d.id IS DISTINCT FROM $4
                   AND NOT EXISTS (SELECT 1 FROM sites.aliases a WHERE a.site_id = $1 AND a.deployment_id = d.id)
                RETURNING d.id, d.started_at, d.finished_at
                """, connection, raw, SitesSql.Uuid(SiteId.Value), SitesSql.Int(owner.Options.Value.Builds.KeepImages), SitesSql.UuidOrNull(site.Production?.Value),
                SitesSql.UuidOrNull(site.Previous?.Value)))
            await using (var reader = await expire.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    expired.Add(ready with
                    {
                        Id = SiteDeploymentId.From(reader.GetGuid(0)),
                        Status = SiteDeploymentStates.Expired,
                        FailureReason = null,
                        ExitCode = null,
                        StartedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                        FinishedAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                    });
                }
            }

            foreach (var gone in expired)
            {
                await WriteEventAsync(owner.Outbox, owner.Audit, connection, raw, SiteDeploymentBuildChanged.Expired, organizationId, gone, Site,
                    SiteDeploymentStates.Ready, now, cancellationToken).ConfigureAwait(false);
            }

            if (expired.Count > 0)
            {
                await QueueRemovalAsync(connection, raw, [.. expired.Select(e => e.Id)], cancellationToken).ConfigureAwait(false);
                moved = true;
            }

            return moved;
        }

        private static async Task<bool> NewerHoldsProductionAsync(NpgsqlConnection connection, NpgsqlTransaction raw, SiteRow site, DeploymentRow ready,
            CancellationToken cancellationToken)
        {
            if (site.Production is not { } production)
            {
                return false;
            }

            await using var command = SitesSql.Command(
                "SELECT (created_at, id) > ($2::timestamptz, $3::uuid) FROM sites.deployments WHERE id = $1",
                connection, raw, SitesSql.Uuid(production.Value), SitesSql.Time(ready.CreatedAt), SitesSql.Uuid(ready.Id.Value));
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }

        private Task<JobId?> QueueRemovalAsync(NpgsqlConnection connection, NpgsqlTransaction raw, IReadOnlyList<SiteDeploymentId> deployments,
            CancellationToken cancellationToken) =>
            owner.Queue.EnqueueAsync(connection, raw, SitesJobs.DeleteImages, new DeleteSiteImages(ProjectId, deployments),
                new EnqueueOptions { OrganizationId = organizationId, ProjectId = ProjectId, RunAt = owner.Time.GetUtcNow() + SitesJobs.ImageRemovalDelay },
                cancellationToken);
    }
}

/// <summary><c>sites.delete_images</c> (spec 0082, AC-6): removes deployments' images, retrying while the executor is away.</summary>
internal sealed partial class DeleteSiteImagesJob(IExecutorClient executor, ILogger<DeleteSiteImagesJob> logger) : IJobHandler<DeleteSiteImages>
{
    public async Task HandleAsync(JobContext<DeleteSiteImages> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        foreach (var deployment in payload.Deployments)
        {
            try
            {
                await executor.DeleteImageAsync(payload.ProjectId.ToString(), deployment.ToString(), cancellationToken).ConfigureAwait(false);
            }
            catch (ExecutorUnavailableException exception)
            {
                LogAway(logger, payload.ProjectId, deployment, exception.Message);
                throw new JobRetryException(TimeSpan.FromSeconds(30));
            }
            catch (ExecutorProblemException exception) when (exception.Problem.Code == SandboxErrors.ImageNotFound.Code)
            {
                // Already gone.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Image of site deployment {DeploymentId} in project {ProjectId} waits for the executor: {Reason}")]
    private static partial void LogAway(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string reason);
}
