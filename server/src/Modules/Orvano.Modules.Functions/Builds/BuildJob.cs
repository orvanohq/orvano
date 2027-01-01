using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Deployments;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Builds;

/// <summary>Builds of one project running in this process: at most one at a time (spec 0055, AC-7).</summary>
internal sealed class BuildGate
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
/// <c>functions.run_build</c> (spec 0055, AC-7): sends a queued build and its stored tar to the executor, marks it
/// <c>building</c> at the executor's <c>started</c> line, stores its log through <see cref="BuildLogWriter"/>, and records
/// the result. Refusals before acceptance retry after 20 seconds until the queue timeout; each transaction holds the
/// project only while it runs.
/// </summary>
internal sealed partial class BuildJob(
    FunctionsDbContext db,
    IProjectDirectory projects,
    IExecutorClient executor,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SourceFiles sources,
    BuildLogSignals<BuildId> signals,
    BuildGate gate,
    FunctionsMetrics metrics,
    IOptions<FunctionsOptions> options,
    TimeProvider time,
    ILogger<BuildJob> logger) : IJobHandler<RunBuild>
{
    private TimeProvider Time => time;

    private IOutboxWriter Outbox => outbox;

    private IAuditWriter Audit => audit;

    private FunctionsMetrics Metrics => metrics;

    private IOptions<FunctionsOptions> Options => options;

    private ILogger<BuildJob> Logger => logger;

    private IExecutorClient Executor => executor;

    private FunctionsDbContext Db => db;

    private BuildLogSignals<BuildId> Signals => signals;

    private SourceFiles Sources => sources;

    private IJobQueue Queue => queue;

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    private static readonly string[] RetryCodes =
    [
        SandboxErrors.Busy.Code, SandboxErrors.DockerUnavailable.Code, SandboxErrors.RuntimeUnavailable.Code, SandboxErrors.DockerTooOld.Code,
        SandboxErrors.DiskQuotaUnavailable.Code, SandboxErrors.BaseImageUnavailable.Code, SandboxErrors.BuildExists.Code,
    ];

    public async Task HandleAsync(JobContext<RunBuild> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (projectId, buildId) = (job.Payload.ProjectId, job.Payload.BuildId);
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var settings = options.Value.Builds;
        var run = new Run(this, job, project.OrganizationId);
        await using var writer = new BuildLogWriter(db, projects, signals, time, logger, settings.MaxLogBytes, projectId, buildId);
        run.Writer = writer;

        var start = await writer.LockedAsync(async (connection, raw, build) =>
            build is null ? null : new Start(build, await FunctionNameAsync(connection, raw, build).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        if (start is null || !start.Build.IsActive)
        {
            return;
        }

        run.Function = start.Function;
        var build = start.Build;
        run.FunctionId = build.FunctionId;
        run.Deploy = build.Deploy;
        LogPicked(logger, projectId, build.FunctionId, buildId, build.Runtime, build.Status, job.Attempt);
        if (build.Status == BuildStatus.Building)
        {
            // An earlier try died after the executor accepted the build; its container went with that call.
            await run.FailAsync(BuildStatus.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!gate.TryEnter(projectId))
        {
            await run.RefusedAsync(busy: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await RunAsync(run, build, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(projectId);
        }
    }

    private async Task RunAsync(Run run, BuildRow build, CancellationToken cancellationToken)
    {
        var writer = run.Writer;
        var projectId = build.ProjectId;
        var running = await writer.LockedAsync(async (connection, raw, _) =>
        {
            await FunctionsSql.LockBuildsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            return await BuildStore.CountActiveAsync(connection, raw, projectId, buildingOnly: true, cancellationToken).ConfigureAwait(false);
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

        var path = sources.PathOf(projectId, build.Id);
        if (!File.Exists(path))
        {
            await run.FailAsync(BuildStatus.Queued, FunctionBuildFailures.SourceMissing, null, "source missing", cancellationToken).ConfigureAwait(false);
            return;
        }

        var runtime = FunctionRuntimes.Find(build.Runtime);
        if (runtime is null)
        {
            await run.FailAsync(BuildStatus.Queued, FunctionBuildFailures.Internal, null, $"the runtime {build.Runtime} is not known to this version", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var spec = Spec(build, runtime, options.Value.Builds);

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, writer.Stopped);
        var accepted = false;
        SandboxBuildLine result;
        writer.Start();
        try
        {
            var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            await using (source.ConfigureAwait(false))
            {
                result = await executor.BuildAsync(spec, source,
                    onStarted: async () =>
                    {
                        accepted = await writer.LockedAsync((connection, raw, current) => run.AcceptAsync(connection, raw, current, call.Token), call.Token)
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
            // Canceled or deleted: that writer already recorded the end; the executor kills the build as this call goes.
            await run.QueueImageRemovalAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && accepted)
        {
            using var grace = new CancellationTokenSource(ShutdownGrace);
            await run.FailAsync(BuildStatus.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", grace.Token).ConfigureAwait(false);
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
            LogStreamLost(logger, projectId, build.Id, exception);
            await run.FailAsync(BuildStatus.Building, FunctionBuildFailures.Interrupted, null, "build interrupted", cancellationToken).ConfigureAwait(false);
            return;
        }

        await run.FinishAsync(result, accepted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The executor's build request for <paramref name="build"/>: its runtime's commands, its own base image and the
    /// instance's build limits. The build job and the image rebuild after a restore (spec 0092, AC-18) both send this.
    /// </summary>
    public static SandboxBuildRequest Spec(BuildRow build, FunctionRuntime runtime, BuildOptions settings)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(settings);
        return new SandboxBuildRequest(build.ProjectId.ToString(), build.Id.ToString(), build.BaseImage, runtime.BuildCommand, runtime.StartCommand,
            new SandboxBuildLimits(settings.MemoryMb, settings.Cpus, (int)settings.Timeout.TotalMilliseconds));
    }

    /// <summary>The executor's refusals before acceptance that may pass with time (spec 0055, AC-7).</summary>
    public static bool IsRetryCode(string code) => RetryCodes.Contains(code);

    private static async Task<string> FunctionNameAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BuildRow build)
    {
        await using var command = FunctionsSql.Command("SELECT name FROM functions.functions WHERE id = $1", connection, transaction, FunctionsSql.Uuid(build.FunctionId.Value));
        return (string?)await command.ExecuteScalarAsync().ConfigureAwait(false) ?? "";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Build {BuildId} of function {FunctionId} in project {ProjectId} ({Runtime}, {Status}), try {Attempt}")]
    private static partial void LogPicked(ILogger logger, ProjectId projectId, FunctionId functionId, BuildId buildId, string runtime, string status, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Build {BuildId} of function {FunctionId} in project {ProjectId} ({Runtime}) ended {Status} {Reason}")]
    private static partial void LogEnded(ILogger logger, ProjectId projectId, FunctionId functionId, BuildId buildId, string runtime, string status, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Build {BuildId} in project {ProjectId} waits: the executor refused it ({Code})")]
    private static partial void LogWaiting(ILogger logger, ProjectId projectId, BuildId buildId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Build {BuildId} in project {ProjectId} lost its executor stream after it started")]
    private static partial void LogStreamLost(ILogger logger, ProjectId projectId, BuildId buildId, Exception exception);

    private sealed record Start(BuildRow Build, string Function);

    /// <summary>What the deployment step does: <paramref name="Line"/> is the <c>system</c> line it adds, if any.</summary>
    private sealed record DeploymentStep(bool Create, bool Activate, string? Line);

    /// <summary>One try's state and its writes.</summary>
    private sealed class Run(BuildJob owner, JobContext<RunBuild> job, OrganizationId organizationId)
    {
        public BuildLogWriter Writer { get; set; } = null!;

        public string Function { get; set; } = "";

        /// <summary>The build's function and whether a success makes a deployment (spec 0060, AC-2), from the build row.</summary>
        public FunctionId FunctionId { get; set; }

        public bool Deploy { get; set; }

        private ProjectId ProjectId => job.Payload.ProjectId;

        private BuildId BuildId => job.Payload.BuildId;

        /// <summary>The executor's <c>started</c> line: <c>queued</c> to <c>building</c>, or false when the build left <c>queued</c>.</summary>
        public async Task<bool> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction raw, BuildRow? build, CancellationToken cancellationToken)
        {
            if (build is not { Status: BuildStatus.Queued })
            {
                return false;
            }

            var now = owner.Time.GetUtcNow();
            await using (var update = FunctionsSql.Command("UPDATE functions.builds SET status = 'building', started_at = $2 WHERE id = $1 AND status = 'queued'",
                connection, raw, FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Time(now)))
            {
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var started = build with { Status = BuildStatus.Building, StartedAt = now };
            await BuildStore.WriteEventAsync(owner.Outbox, owner.Audit, connection, raw, FunctionBuildChanged.Started, organizationId, started, Function,
                BuildStatus.Queued, now, cancellationToken).ConfigureAwait(false);
            owner.Metrics.Accepted(build.Runtime, now - build.CreatedAt);
            return true;
        }

        /// <summary>A refusal before acceptance that may pass: wait 20 seconds, or fail at the queue timeout or the last try.</summary>
        public async Task RefusedAsync(bool busy, CancellationToken cancellationToken, string code = "busy")
        {
            var settings = owner.Options.Value.Builds;
            var build = await Writer.LockedAsync((_, _, current) => Task.FromResult(current), cancellationToken).ConfigureAwait(false);
            if (build is not { Status: BuildStatus.Queued })
            {
                return;
            }

            var now = owner.Time.GetUtcNow();
            var lastTry = job.Attempt >= FunctionsJobs.RunBuild.Options.MaxAttempts;
            if (now >= build.CreatedAt + settings.QueueTimeout || lastTry)
            {
                await FailAsync(BuildStatus.Queued, busy ? FunctionBuildFailures.QueueTimeout : FunctionBuildFailures.ExecutorUnavailable, null,
                    busy ? "queue timeout" : "executor unavailable", cancellationToken).ConfigureAwait(false);
                return;
            }

            LogWaiting(owner.Logger, ProjectId, BuildId, code);
            throw new JobRetryException(RetryDelay);
        }

        /// <summary>The executor's problem before acceptance (spec 0055, AC-7).</summary>
        public async Task ProblemAsync(string code, CancellationToken cancellationToken)
        {
            if (RetryCodes.Contains(code))
            {
                if (code == SandboxErrors.BuildExists.Code && job.Attempt >= 3)
                {
                    // A dead try's container may have committed an image under this build's name: remove it first.
                    try
                    {
                        await owner.Executor.DeleteImageAsync(ProjectId.ToString(), BuildId.ToString(), cancellationToken).ConfigureAwait(false);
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
                    "the source is larger than the executor's Executor:Builds:MaxSourceMb; Functions:Builds:MaxSourceMb must not exceed it"),
                _ when code == SandboxErrors.BaseImageNotAllowed.Code => (FunctionBuildFailures.RuntimeUnavailable,
                    "the executor does not allow this runtime image: check Executor:Builds:BaseImages and Executor:Builds:RuntimeRegistry against Functions:Runtimes:Registry"),
                _ when code == SandboxErrors.LimitOutOfRange.Code => (FunctionBuildFailures.Internal,
                    "a build limit is above the executor's maximum: check Functions:Builds:MemoryMb, Functions:Builds:Cpus and Functions:Builds:Timeout against the executor's Builds:MaxMemoryMb, Builds:MaxCpus and Builds:MaxTimeout"),
                _ => (FunctionBuildFailures.Internal, $"the executor refused the build ({code})"),
            };
            await FailAsync(BuildStatus.Queued, reason, null, line, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The executor's result line.</summary>
        public async Task FinishAsync(SandboxBuildLine result, bool accepted, CancellationToken cancellationToken)
        {
            var expected = accepted ? BuildStatus.Building : BuildStatus.Queued;
            if (result.Status == "succeeded" && accepted && result.ImageId is { Length: > 0 } imageId)
            {
                await EndAsync(expected, BuildStatus.Succeeded, null, null, imageId, result.BaseImageId, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            var reason = result.Reason is FunctionBuildFailures.ExitCode or FunctionBuildFailures.Timeout or FunctionBuildFailures.OutOfMemory
                or FunctionBuildFailures.DiskLimit or FunctionBuildFailures.StartFailed
                ? result.Reason
                : FunctionBuildFailures.Internal;
            await EndAsync(expected, BuildStatus.Failed, reason, reason == FunctionBuildFailures.ExitCode ? result.ExitCode : null, null, result.BaseImageId, null,
                cancellationToken).ConfigureAwait(false);
        }

        public Task FailAsync(string expected, string reason, long? exitCode, string line, CancellationToken cancellationToken) =>
            EndAsync(expected, BuildStatus.Failed, reason, exitCode, null, null, line, cancellationToken);

        /// <summary>Queues the removal of this build's image, for a try that lost a race to a cancel or a delete.</summary>
        public async Task QueueImageRemovalAsync(CancellationToken cancellationToken)
        {
            await using var transaction = await owner.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = FunctionsSql.Raw(owner.Db, transaction);
            await QueueRemovalAsync(connection, raw, [BuildId], cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task EndAsync(string expected, string status, string? reason, long? exitCode, string? imageId, string? baseImageId, string? line,
            CancellationToken cancellationToken)
        {
            if (line is not null)
            {
                Writer.AppendSystem(line);
            }

            var deploying = status == BuildStatus.Succeeded && Deploy;
            var activated = false;
            var ended = await Writer.LockedAsync(deploying ? FunctionId : null, async (connection, raw, build) =>
            {
                if (build is null || build.Status != expected)
                {
                    if (imageId is not null)
                    {
                        await QueueRemovalAsync(connection, raw, [BuildId], cancellationToken).ConfigureAwait(false);
                    }

                    return null;
                }

                var now = owner.Time.GetUtcNow();
                DeploymentStep? step = null;
                if (deploying)
                {
                    // Spec 0060, AC-2: decided under the function's row lock; any line it writes lands before the final status.
                    step = await DecideDeploymentAsync(connection, raw, build, cancellationToken).ConfigureAwait(false);
                    if (step.Line is { } line)
                    {
                        build = await BuildLogs.AppendAsync(connection, raw, build, [new PendingLine(FunctionBuildLogSource.System, line)],
                            owner.Options.Value.Builds.MaxLogBytes, now, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!await BuildStore.FinishAsync(connection, raw, build.Id, expected, status, reason, exitCode, imageId, baseImageId, now, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return null;
                }

                var final = build with
                {
                    Status = status,
                    FailureReason = reason,
                    ExitCode = exitCode,
                    ImageId = imageId,
                    BaseImageId = baseImageId ?? build.BaseImageId,
                    FinishedAt = now,
                };
                DeploymentRow? deployment = null;
                DeploymentId? previous = null;
                if (step is { Create: true })
                {
                    (deployment, previous) = await DeploymentStore.InsertAsync(connection, raw, final, step.Activate, now, cancellationToken).ConfigureAwait(false);
                    final = final with { DeploymentId = deployment.Id };
                    activated = deployment.Active;
                }

                await BuildStore.WriteEventAsync(owner.Outbox, owner.Audit, connection, raw,
                    status == BuildStatus.Succeeded ? FunctionBuildChanged.Succeeded : FunctionBuildChanged.Failed, organizationId, final, Function, expected, now,
                    cancellationToken).ConfigureAwait(false);
                if (deployment is not null)
                {
                    await DeploymentStore.WriteCreatedEventsAsync(new DeploymentWriters(owner.Outbox, owner.Audit), connection, raw, organizationId, Function, deployment,
                        previous, now, cancellationToken).ConfigureAwait(false);
                }

                if (status == BuildStatus.Succeeded)
                {
                    await TrimSucceededAsync(connection, raw, final, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await QueueRemovalAsync(connection, raw, [BuildId], cancellationToken).ConfigureAwait(false);
                }

                return final;
            }, cancellationToken).ConfigureAwait(false);

            if (activated)
            {
                owner.Metrics.DeploymentActivated();
            }

            if (ended is not null)
            {
                owner.Signals.Pulse(BuildId);

                // Spec 0092, AC-18: a succeeded build keeps its source, so its image can be built again after a restore.
                if (ended.Status != BuildStatus.Succeeded)
                {
                    owner.Sources.Delete(ProjectId, BuildId);
                }

                owner.Metrics.BuildEnded(ended.Runtime, ended.Status, ended.FailureReason, ended.DurationMs);
                LogEnded(owner.Logger, ProjectId, ended.FunctionId, BuildId, ended.Runtime, ended.Status, ended.FailureReason);
            }
        }

        /// <summary>
        /// Whether the build's deployment is made and made active (spec 0060, AC-2): read under the function's row lock,
        /// which the caller holds. Not made at the cap; made inactive when a newer build's deployment is active.
        /// </summary>
        private async Task<DeploymentStep> DecideDeploymentAsync(NpgsqlConnection connection, NpgsqlTransaction raw, BuildRow build, CancellationToken cancellationToken)
        {
            var max = owner.Options.Value.Deployments.MaxPerFunction;
            if (await DeploymentStore.CountAsync(connection, raw, build.FunctionId, cancellationToken).ConfigureAwait(false) >= max)
            {
                return new DeploymentStep(false, false, "deployment not created: the function has the most deployments allowed");
            }

            var active = await DeploymentStore.FindActiveAsync(connection, raw, build.FunctionId, cancellationToken).ConfigureAwait(false);
            return active is not null && active.IsNewerBuildThan(build.CreatedAt, build.Id)
                ? new DeploymentStep(true, false, "deployment created, not activated: a newer deployment is active")
                : new DeploymentStep(true, true, null);
        }

        /// <summary>Deletes the function's succeeded builds past the newest <c>KeepSucceeded</c> (spec 0055, AC-13), queuing their images' removal. A build with a deployment is never counted or deleted (spec 0060, AC-6).</summary>
        private async Task TrimSucceededAsync(NpgsqlConnection connection, NpgsqlTransaction raw, BuildRow build, CancellationToken cancellationToken)
        {
            var keep = owner.Options.Value.Builds.KeepSucceeded;
            var gone = new List<BuildId>();
            await using (var delete = FunctionsSql.Command("""
                DELETE FROM functions.builds b WHERE b.id IN (
                    SELECT id FROM functions.builds x WHERE x.function_id = $1 AND x.status = 'succeeded'
                       AND NOT EXISTS (SELECT 1 FROM functions.deployments d WHERE d.build_id = x.id)
                     ORDER BY x.created_at DESC, x.id DESC OFFSET $2)
                  AND NOT EXISTS (SELECT 1 FROM functions.deployments d WHERE d.build_id = b.id)
                RETURNING b.id
                """, connection, raw, FunctionsSql.Uuid(build.FunctionId.Value), FunctionsSql.Int(keep)))
            await using (var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    gone.Add(BuildId.From(reader.GetGuid(0)));
                }
            }

            if (gone.Count > 0)
            {
                await QueueRemovalAsync(connection, raw, gone, cancellationToken).ConfigureAwait(false);
            }
        }

        private Task<JobId?> QueueRemovalAsync(NpgsqlConnection connection, NpgsqlTransaction raw, IReadOnlyList<BuildId> builds, CancellationToken cancellationToken) =>
            owner.Queue.EnqueueAsync(connection, raw, FunctionsJobs.DeleteImages, new DeleteImages(ProjectId, builds),
                new EnqueueOptions { OrganizationId = organizationId, ProjectId = ProjectId, RunAt = owner.Time.GetUtcNow() + FunctionsJobs.ImageRemovalDelay },
                cancellationToken);
    }
}
