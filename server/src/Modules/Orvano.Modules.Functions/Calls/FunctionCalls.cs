using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Invocations;
using Orvano.Modules.Functions.Runs;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// A call's request as the function will see it, the caller's headers already filtered (AC-2, AC-5). <paramref name="OnDomain"/>
/// is a call on the function's custom domain (spec 0083, AC-10), whose answer keeps more of the function's headers.
/// </summary>
internal sealed record CallInput(string Method, string Path, string? Query, Dictionary<string, string> Headers, byte[] Body, bool OnDomain = false);

/// <summary>What a call came to: a refusal or failure, or the function's answer.</summary>
internal abstract record CallOutcome;

/// <summary>A problem to answer, with the run when one was recorded.</summary>
internal sealed record CallProblem(ErrorDefinition Error, string Detail, RunId? Run, int? RetryAfterSeconds = null) : CallOutcome;

/// <summary>The function's answer, filtered and redacted (AC-6).</summary>
internal sealed record CallAnswer(RunId Run, int Status, Dictionary<string, string> Headers, byte[] Body, long DurationMs, bool ColdStart) : CallOutcome;

/// <summary>The caller went away during the call; the run was recorded as <c>canceled</c>.</summary>
internal sealed record CallCanceled(RunId Run) : CallOutcome;

/// <summary>A call that passed its rule, its deployment and its depth check (AC-2, AC-3, AC-8).</summary>
internal sealed record PreparedCall(ProjectId ProjectId, FoundFunction Function, InvocationTarget Target, CallCaller Caller, CallTrigger Trigger, TimeSpan FindTook)
{
    /// <summary>The trigger a triggered call fires for (spec 0064, AC-14), recorded on its run; null for <c>/fn</c> and invoke.</summary>
    public TriggerId? TriggerId { get; init; }
}

/// <summary>
/// The one call path both surfaces run (spec 0062): <c>/fn</c> and <c>function.invoke</c>. Scoped. It logs IDs, outcomes and
/// reasons only: never a body, a header value, a query, a path, a log line, a key, a token or a secret value.
/// </summary>
internal sealed partial class FunctionCalls(
    FunctionInvoker invoker,
    NpgsqlDataSource database,
    IKeyedHash hash,
    IOptions<FunctionsOptions> options,
    FunctionsMetrics metrics,
    TimeProvider time,
    ITenantLog tenantLog,
    IUsageCounter usage,
    ILogger<FunctionCalls> logger)
{
    /// <summary>The <c>404</c> every closed, missing or unknown project function answers alike (AC-3).</summary>
    public static CallProblem NotFound(string name) =>
        new(FunctionsErrors.FunctionNotFound, $"The project has no function named '{(FunctionName.IsValid(name) ? name : "?")}' that you may call.", null);

    /// <summary>
    /// The <c>503</c> a call answers while its deployment's image is built again after an instance restore (spec 0092, AC-18),
    /// with <c>Retry-After: 30</c>.
    /// </summary>
    public static CallProblem Rebuilding(string name) =>
        new(FunctionsErrors.Rebuilding, $"The function '{name}' is being rebuilt after an instance restore.", null, RebuildRetryAfterSeconds);

    /// <summary>The <c>Retry-After</c> seconds of a <c>function.rebuilding</c> answer.</summary>
    public const int RebuildRetryAfterSeconds = 30;

    /// <summary>Finds the function, matches its invoke rule, checks its deployment and the depth. Opens no secret.</summary>
    public async Task<(PreparedCall? Call, CallProblem? Problem)> PrepareAsync(ProjectId projectId, string name, CallCaller caller, CallTrigger trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var watch = Stopwatch.StartNew();
        var found = await invoker.FindAsync(projectId, name, cancellationToken).ConfigureAwait(false);
        if (found is null || !(caller.Permission.Bypass || InvokeRules.Allows(found.InvokeRules, caller.Permission)))
        {
            metrics.Called(CallTriggers.Name(trigger), "not_found");
            return (null, NotFound(name));
        }

        if (found.Target is not { } target)
        {
            invoker.NotDeployed(projectId, found.FunctionId);
            metrics.Called(CallTriggers.Name(trigger), "not_deployed");
            return (null, new CallProblem(FunctionsErrors.NotDeployed, $"The function '{found.Name}' has no active deployment.", null));
        }

        var max = options.Value.Calls.MaxDepth;
        if (caller.Depth > max)
        {
            LogDepthExceeded(logger, projectId, found.FunctionId, caller.ParentRunId, caller.Depth);
            metrics.Called(CallTriggers.Name(trigger), "depth_exceeded");
            return (null, new CallProblem(FunctionsErrors.DepthExceeded, $"This call would be {caller.Depth} deep; functions may call each other at most {max} deep.", null));
        }

        if (target.Rebuilding)
        {
            metrics.Called(CallTriggers.Name(trigger), "rebuilding");
            return (null, Rebuilding(found.Name));
        }

        return (new PreparedCall(projectId, found, target, caller, trigger, watch.Elapsed), null);
    }

    /// <summary>
    /// Finds a triggered call's function by ID and checks its deployment and the depth (spec 0064, AC-10): a trigger is a member's
    /// standing decision, so no invoke rule is matched. Opens no secret. The problem's error tells the caller which refusal it was.
    /// </summary>
    public async Task<(PreparedCall? Call, CallProblem? Problem, FoundFunction? Function)> PrepareTriggeredAsync(ProjectId projectId, FunctionId functionId,
        TriggerId triggerId, CallCaller caller, CallTrigger trigger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var watch = Stopwatch.StartNew();
        var found = await invoker.FindByIdAsync(projectId, functionId, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return (null, NotFound("?"), null);
        }

        if (caller.Depth > options.Value.Calls.MaxDepth)
        {
            LogDepthExceeded(logger, projectId, found.FunctionId, caller.ParentRunId, caller.Depth);
            metrics.Called(CallTriggers.Name(trigger), "depth_exceeded");
            return (null, new CallProblem(FunctionsErrors.DepthExceeded, "The call would pass the depth cap.", null), found);
        }

        if (found.Target is not { } target)
        {
            invoker.NotDeployed(projectId, found.FunctionId);
            metrics.Called(CallTriggers.Name(trigger), "not_deployed");
            return (null, new CallProblem(FunctionsErrors.NotDeployed, $"The function '{found.Name}' has no active deployment.", null), found);
        }

        if (target.Rebuilding)
        {
            metrics.Called(CallTriggers.Name(trigger), "rebuilding");
            return (null, Rebuilding(found.Name), found);
        }

        return (new PreparedCall(projectId, found, target, caller, trigger, watch.Elapsed) { TriggerId = triggerId }, null, found);
    }

    /// <summary>Opens the secrets, issues the key, runs the call, records the run and shapes the answer.</summary>
    public async Task<CallOutcome> RunAsync(PreparedCall call, OrganizationId organizationId, CallInput input, RequestId requestId, IPAddress? clientIp,
        CancellationToken aborted)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(input);
        var trigger = CallTriggers.Name(call.Trigger);
        var target = call.Target;
        var watch = Stopwatch.StartNew();
        var secrets = await invoker.OpenSecretsAsync(call.ProjectId, target, aborted).ConfigureAwait(false);
        metrics.Prepared(call.FindTook + watch.Elapsed);
        if (secrets is null)
        {
            metrics.Called(trigger, "secrets_unavailable");
            return new CallProblem(FunctionsErrors.SecretsUnavailable, "A project secret could not be opened, so the function was not called.", null);
        }

        var settings = options.Value;
        var limits = InvocationPlan.Effective(target.Limits, settings.Runs);
        var runId = RunId.New();
        var startedAt = time.GetUtcNow();
        var key = new FunctionKey(organizationId, call.ProjectId, target.FunctionId, runId, call.Caller.Depth,
            startedAt + TimeSpan.FromMilliseconds(limits.TimeoutMs) + settings.Calls.KeyGrace, call.Function.Name).Issue(hash);
        var headers = new Dictionary<string, string>(input.Headers, StringComparer.OrdinalIgnoreCase);
        CallHeaders.AddContext(headers, runId, requestId, call.Trigger, call.Caller, clientIp, key);
        var request = new SandboxHttpRequest(input.Method, input.Path, input.Query, headers, input.Body.Length == 0 ? null : Convert.ToBase64String(input.Body));
        var invocation = InvocationPlan.Build(call.ProjectId, target, secrets, settings.Runs, request,
            InvocationPlan.ContextEnv(settings.Calls.ApiUrl, call.ProjectId, call.Function.Name, target));

        FunctionInvocation invoked;
        try
        {
            invoked = await invoker.RunAsync(call.ProjectId, target, invocation, aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            var canceledAt = (long)(time.GetUtcNow() - startedAt).TotalMilliseconds;
            await RecordAsync(call, runId, requestId, startedAt, input.Method, "canceled", null, canceledAt, false, "[]", 0, false).ConfigureAwait(false);
            metrics.Called(trigger, "canceled");
            LogCall(logger, call.ProjectId, target.FunctionId, target.DeploymentId, runId, requestId, trigger, "canceled");
            return new CallCanceled(runId);
        }

        var redact = call.Caller.UserToken is { } token ? new[] { key, token } : [key];
        if (invoked.Result is not { } result)
        {
            var (outcome, error, retry) = invoked.Failure switch
            {
                FunctionInvokeFailure.Busy => ("busy", FunctionsErrors.CallBusy, (int?)1),
                FunctionInvokeFailure.ExecutorUnavailable => ("unavailable", FunctionsErrors.CallUnavailable, 5),
                _ => ("failed", FunctionsErrors.CallFailed, (int?)null),
            };
            var elapsed = (long)(time.GetUtcNow() - startedAt).TotalMilliseconds;
            var recorded = await RecordAsync(call, runId, requestId, startedAt, input.Method, outcome, null, elapsed, false, "[]", 0, false).ConfigureAwait(false);
            metrics.Called(trigger, outcome);
            LogCall(logger, call.ProjectId, target.FunctionId, target.DeploymentId, runId, requestId, trigger, outcome);
            return new CallProblem(error, Detail(outcome), recorded ? runId : null, retry);
        }

        var name = InvocationPlan.Name(result.Outcome);
        if (result.Outcome == SandboxOutcome.Ok && (result.Status is not { } answered || !CallAnswers.IsValidStatus(answered)))
        {
            name = "bad_answer";
        }

        var logs = RunLogShaper.Shape(result.Logs, result.LogsDropped, secrets.Values, key, call.Caller.UserToken, settings.RunHistory.MaxLogBytes);
        var ok = name == "ok";
        var stored = await RecordAsync(call, runId, requestId, startedAt, input.Method, name, ok ? result.Status : null, result.DurationMs, result.ColdStart, logs.Json,
            logs.Dropped, result.LogsComplete && logs.Dropped == 0).ConfigureAwait(false);
        metrics.Called(trigger, name);
        LogCall(logger, call.ProjectId, target.FunctionId, target.DeploymentId, runId, requestId, trigger, name);
        if (!ok)
        {
            var error = name switch
            {
                "timeout" => FunctionsErrors.CallTimeout,
                "out_of_memory" => FunctionsErrors.CallOutOfMemory,
                "crashed" => FunctionsErrors.CallCrashed,
                "start_failed" => FunctionsErrors.CallStartFailed,
                "bad_answer" => FunctionsErrors.BadAnswer,
                _ => FunctionsErrors.ResponseTooLarge,
            };
            return new CallProblem(error, Detail(name), stored ? runId : null);
        }

        var status = result.Status!.Value;
        var kept = CallAnswers.Headers(result.Headers, redact, input.OnDomain);
        var body = CallAnswers.HasNoBody(status, input.Method) || result.BodyBase64 is null
            ? []
            : CallAnswers.Body(Convert.FromBase64String(result.BodyBase64), kept, redact);
        return new CallAnswer(runId, status, kept, body, result.DurationMs, result.ColdStart);
    }

    private async Task<bool> RecordAsync(PreparedCall call, RunId runId, RequestId requestId, DateTimeOffset startedAt, string method, string outcome, int? status, long durationMs,
        bool coldStart, string logs, int dropped, bool complete)
    {
        var target = call.Target;
        try
        {
            // CancellationToken.None: a caller who went away still leaves the run (AC-11).
            var run = new RunToRecord(runId, call.ProjectId, target.FunctionId, target.DeploymentId, call.Caller.ParentRunId,
                call.Trigger, call.TriggerId, call.Caller.Type, call.Caller.Id, method, call.Caller.Depth, requestId, outcome, status, Math.Max(0, durationMs), coldStart,
                startedAt, logs, dropped, complete);
            await RunStore.InsertAsync(database, run, CancellationToken.None).ConfigureAwait(false);

            // Spec 0065, AC-2: the run's lines and its end reach the tenant log stream once the row is stored.
            RunLogStream.Write(tenantLog, run);

            // Spec 0084, AC-2: counted once the row is stored.
            RunUsage.Count(usage, run, time.GetUtcNow());
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            metrics.RunRecordFailed();
            LogRecordFailed(logger, call.ProjectId, target.FunctionId, runId, requestId, exception.GetType().Name);
            return false;
        }
    }

    private static string Detail(string outcome) => outcome switch
    {
        "busy" => "Every run container the function may use is busy.",
        "unavailable" => "The executor could not be reached or cannot run containers right now.",
        "timeout" => "The function did not answer within its timeout.",
        "out_of_memory" => "The function used more than its memory and was stopped.",
        "crashed" => "The function's process ended before it answered.",
        "start_failed" => "The function's container did not become ready.",
        "bad_answer" => "The function answered with a status outside 200 to 599.",
        "response_too_large" => "The function's answer passed the executor's caps.",
        _ => string.Create(CultureInfo.InvariantCulture, $"The call could not be made ({outcome})."),
    };

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Call of function {FunctionId} in project {ProjectId}, deployment {DeploymentId}, run {RunId}, request {RequestId} ({Trigger}): {Outcome}")]
    private static partial void LogCall(ILogger logger, ProjectId projectId, FunctionId functionId, DeploymentId deploymentId, RunId runId, RequestId requestId,
        string trigger, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Call of function {FunctionId} in project {ProjectId} refused: depth {Depth}, parent run {ParentRunId}")]
    private static partial void LogDepthExceeded(ILogger logger, ProjectId projectId, FunctionId functionId, RunId? parentRunId, int depth);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Run {RunId} of function {FunctionId} in project {ProjectId}, request {RequestId}, was not recorded ({ExceptionType})")]
    private static partial void LogRecordFailed(ILogger logger, ProjectId projectId, FunctionId functionId, RunId runId, RequestId requestId, string exceptionType);
}
