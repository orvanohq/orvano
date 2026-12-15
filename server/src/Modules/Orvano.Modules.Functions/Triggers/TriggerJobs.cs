using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Scheduling;
using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Runs;
using Orvano.Wire.Ids;
using EventId = Orvano.Wire.Ids.EventId;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>How one try of a triggered call ended (spec 0064, AC-14, AC-15).</summary>
/// <param name="Outcome">The run's outcome, or <c>gone</c> when the function no longer exists (no run).</param>
/// <param name="Retry">Whether the outcome is <c>busy</c> or <c>unavailable</c>, the two tried again.</param>
internal sealed record TriggerTry(string Outcome, bool Retry);

/// <summary>
/// The one fire path both trigger jobs share (spec 0064, AC-8 to AC-15): the call through <see cref="FunctionCalls"/> as the
/// <c>system</c> caller, and a refusal run when the try stops before the executor. It logs IDs and outcomes only.
/// </summary>
internal sealed partial class TriggerCalls(FunctionCalls calls, NpgsqlDataSource database, IOptions<FunctionsOptions> options, TimeProvider time,
    ITenantLog tenantLog, IUsageCounter usage, ILogger<TriggerCalls> logger)
{
    public const string TriggerIdHeader = "Orvano-Trigger-Id";
    public const string EventIdHeader = "Orvano-Event-Id";
    public const string EventTypeHeader = "Orvano-Event-Type";

    /// <summary>One try: <c>POST /</c> with <paramref name="body"/> and <paramref name="headers"/> plus the context headers.</summary>
    public async Task<TriggerTry> FireAsync(ProjectId projectId, OrganizationId organizationId, TriggerRow trigger, CallTrigger kind, int depth, RunId? parentRunId,
        byte[] body, Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        var caller = CallCaller.System(depth, parentRunId);
        var (prepared, problem, found) = await calls.PrepareTriggeredAsync(projectId, trigger.FunctionId, trigger.Id, caller, kind, cancellationToken)
            .ConfigureAwait(false);
        if (prepared is null)
        {
            if (found is null)
            {
                return new TriggerTry("gone", false);
            }

            // Spec 0092, AC-18: the image is being built again after a restore; try again like a busy function.
            if (problem!.Error == FunctionsErrors.Rebuilding)
            {
                return new TriggerTry("rebuilding", true);
            }

            var refused = problem!.Error == FunctionsErrors.DepthExceeded ? "depth_exceeded" : "not_deployed";
            await RecordRefusalAsync(projectId, found.FunctionId, null, parentRunId, kind, trigger.Id,
                Math.Min(depth, options.Value.Calls.MaxDepth + 1), refused).ConfigureAwait(false);
            return new TriggerTry(refused, false);
        }

        var input = new CallInput("POST", "/", null, headers, body);
        var outcome = await calls.RunAsync(prepared, organizationId, input, RequestId.New(), null, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case CallProblem { Run: null } secrets when secrets.Error == FunctionsErrors.SecretsUnavailable:
                await RecordRefusalAsync(projectId, prepared.Function.FunctionId, prepared.Target.DeploymentId, parentRunId, kind, trigger.Id, depth,
                    "secrets_unavailable").ConfigureAwait(false);
                return new TriggerTry("secrets_unavailable", false);
            case CallProblem busy when busy.Error == FunctionsErrors.CallBusy:
                return new TriggerTry("busy", true);
            case CallProblem away when away.Error == FunctionsErrors.CallUnavailable:
                return new TriggerTry("unavailable", true);
            case CallProblem failed:
                return new TriggerTry(failed.Error.Code, false);
            case CallCanceled:
                cancellationToken.ThrowIfCancellationRequested();
                return new TriggerTry("canceled", false);
            default:
                return new TriggerTry("ok", false);
        }
    }

    /// <summary>The wait before the next try of a <c>busy</c> or <c>unavailable</c> firing: 5, 20, then 80 seconds (AC-15).</summary>
    public static TimeSpan RetryDelay(int attempt) => TimeSpan.FromSeconds(5 * Math.Pow(4, Math.Clamp(attempt - 1, 0, 4)));

    private async Task RecordRefusalAsync(ProjectId projectId, FunctionId functionId, DeploymentId? deploymentId, RunId? parentRunId, CallTrigger kind,
        TriggerId triggerId, int depth, string outcome)
    {
        var run = RunStore.Refusal(projectId, functionId, deploymentId, parentRunId, kind, triggerId, depth, outcome, time.GetUtcNow());
        try
        {
            // CancellationToken.None, as spec 0062's call path: a refusal still leaves its run.
            await RunStore.InsertAsync(database, run, CancellationToken.None).ConfigureAwait(false);

            // Spec 0065, AC-2: a refused try's run end reaches the tenant log stream once its row is stored.
            RunLogStream.Write(tenantLog, run);

            // Spec 0084, AC-2: counted once the row is stored.
            RunUsage.Count(usage, run, time.GetUtcNow());
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            LogRecordFailed(logger, projectId, functionId, run.Id, exception.GetType().Name);
        }

        LogRefused(logger, projectId, functionId, triggerId, run.Id, outcome);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} of function {FunctionId} in project {ProjectId}, run {RunId}: {Outcome}")]
    private static partial void LogRefused(ILogger logger, ProjectId projectId, FunctionId functionId, TriggerId triggerId, RunId runId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of function {FunctionId} in project {ProjectId} was not recorded ({ExceptionType})")]
    private static partial void LogRecordFailed(ILogger logger, ProjectId projectId, FunctionId functionId, RunId runId, string exceptionType);
}

/// <summary>
/// <c>functions.fire_event</c> (spec 0064, AC-8, AC-13, AC-15): reads the firing and its trigger, calls the function with the
/// stored event body, and deletes the firing when the try ends, unless it is tried again.
/// </summary>
internal sealed partial class FireEventJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    TriggerCalls calls,
    IOptions<FunctionsOptions> options,
    FunctionsMetrics metrics,
    ILogger<FireEventJob> logger) : IJobHandler<FireEvent>
{
    public async Task HandleAsync(JobContext<FireEvent> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        if (job.OrganizationId is not { } organizationId)
        {
            return;
        }

        TriggerFiring? firing;
        TriggerRow? trigger;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            firing = await TriggerStore.FindFiringAsync(connection, transaction, job.Payload.FiringId, cancellationToken).ConfigureAwait(false);
            if (firing is null)
            {
                // AC-13: its trigger or function was deleted (the cascade took the firing), or the trim did.
                return;
            }

            trigger = await TriggerStore.FindByIdAsync(connection, transaction, firing.TriggerId, cancellationToken).ConfigureAwait(false);
            if (trigger is null || !trigger.Enabled)
            {
                await TriggerStore.DeleteFiringAsync(connection, transaction, firing.Id, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                metrics.TriggerFiring("event", "skipped");
                return;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json",
            [TriggerCalls.TriggerIdHeader] = trigger.Id.ToString(),
            [TriggerCalls.EventIdHeader] = firing.EventId.ToString(),
            [TriggerCalls.EventTypeHeader] = firing.EventType,
        };
        var tried = await calls.FireAsync(projectId, organizationId, trigger, CallTrigger.Event, firing.Depth, firing.ParentRunId, Encoding.UTF8.GetBytes(firing.Body),
            headers, cancellationToken).ConfigureAwait(false);
        if (tried.Retry && job.Attempt < options.Value.Triggers.MaxAttempts)
        {
            metrics.TriggerFiring("event", "retried");
            LogRetry(logger, projectId, trigger.Id, firing.EventId, tried.Outcome, job.Attempt);
            throw new JobRetryException(TriggerCalls.RetryDelay(job.Attempt));
        }

        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await TriggerStore.DeleteFiringAsync(connection, transaction, firing.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        metrics.TriggerFiring("event", "called");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} in project {ProjectId} tries event {EventId} again after {Outcome}, try {Attempt}")]
    private static partial void LogRetry(ILogger logger, ProjectId projectId, TriggerId triggerId, EventId eventId, string outcome, int attempt);
}

/// <summary>
/// <c>functions.fire_cron</c> (spec 0064, AC-9, AC-13, AC-15): one due time of a cron trigger's schedule. A trigger that no longer
/// exists deletes its schedule and ends; a disabled one ends with no run.
/// </summary>
internal sealed partial class FireCronJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IScheduler scheduler,
    TriggerCalls calls,
    IOptions<FunctionsOptions> options,
    FunctionsMetrics metrics,
    TimeProvider time,
    ILogger<FireCronJob> logger) : IJobHandler<FireCron>
{
    public async Task HandleAsync(JobContext<FireCron> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var triggerId = job.Payload.TriggerId;
        if (job.ProjectId is not { } projectId || job.OrganizationId is not { } organizationId)
        {
            return;
        }

        var firedAt = time.GetUtcNow();
        TriggerRow? trigger;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            trigger = await TriggerStore.FindByIdAsync(connection, transaction, triggerId, cancellationToken).ConfigureAwait(false);
            if (trigger is null)
            {
                await scheduler.DeleteAsync(connection, transaction, TriggerSchedules.Name(triggerId), cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                LogOrphan(logger, projectId, triggerId);
                return;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!trigger.Enabled || !trigger.IsCron)
        {
            metrics.TriggerFiring("cron", "skipped");
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json",
            [TriggerCalls.TriggerIdHeader] = trigger.Id.ToString(),
        };
        var tried = await calls.FireAsync(projectId, organizationId, trigger, CallTrigger.Cron, 1, null, Body(trigger, firedAt), headers, cancellationToken)
            .ConfigureAwait(false);
        if (tried.Retry && job.Attempt < options.Value.Triggers.MaxAttempts)
        {
            metrics.TriggerFiring("cron", "retried");
            LogRetry(logger, projectId, trigger.Id, tried.Outcome, job.Attempt);
            throw new JobRetryException(TriggerCalls.RetryDelay(job.Attempt));
        }

        metrics.TriggerFiring("cron", "called");
    }

    /// <summary>The cron call's body (AC-9): <c>{"trigger_id", "cron", "time_zone", "fired_at"}</c>.</summary>
    public static byte[] Body(TriggerRow trigger, DateTimeOffset firedAt)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("trigger_id", trigger.Id.ToString());
            writer.WriteString("cron", trigger.Cron);
            writer.WriteString("time_zone", trigger.TimeZone);
            writer.WriteString("fired_at", firedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cron trigger {TriggerId} in project {ProjectId} no longer exists; its schedule was deleted")]
    private static partial void LogOrphan(ILogger logger, ProjectId projectId, TriggerId triggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cron trigger {TriggerId} in project {ProjectId} tries again after {Outcome}, try {Attempt}")]
    private static partial void LogRetry(ILogger logger, ProjectId projectId, TriggerId triggerId, string outcome, int attempt);
}
