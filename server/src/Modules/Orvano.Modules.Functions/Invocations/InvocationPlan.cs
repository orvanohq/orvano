using Orvano.Modules.Functions.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Invocations;

/// <summary>Why the invoker did not get an answer from the function (spec 0060, AC-10).</summary>
internal enum FunctionInvokeFailure
{
    /// <summary>No function of that name in the project.</summary>
    NotFound,

    /// <summary>The function has no active deployment.</summary>
    NotDeployed,

    /// <summary>A project secret did not open; the call was not sent.</summary>
    SecretsUnavailable,

    /// <summary>The function's concurrency is in use (<c>sandbox.busy</c>).</summary>
    Busy,

    /// <summary>The executor could not be reached or cannot run containers.</summary>
    ExecutorUnavailable,

    /// <summary>Any other executor problem; logged with the deployment ID.</summary>
    Internal,
}

/// <summary>The answer of <see cref="FunctionInvoker.InvokeAsync"/>: the executor's result, or why there is none.</summary>
internal sealed record FunctionInvocation(SandboxInvocationResult? Result, FunctionInvokeFailure? Failure)
{
    public static FunctionInvocation Failed(FunctionInvokeFailure failure) => new(null, failure);
}

/// <summary>What the invoker reads for one call: the function's ID and stored limits, and its active deployment's image.</summary>
internal sealed record InvocationTarget(FunctionId FunctionId, RunLimits Limits, DeploymentId DeploymentId, BuildId BuildId, string ImageId)
{
    /// <summary>
    /// Whether the active build's image is being built again after an instance restore (spec 0092, AC-18): a call answers
    /// <c>503</c> <c>function.rebuilding</c> instead of reaching the executor.
    /// </summary>
    public bool Rebuilding { get; init; }
}

/// <summary>A function found for a call (spec 0062): its invoke rule, and its call target or null when it has no active deployment.</summary>
internal sealed record FoundFunction(FunctionId FunctionId, string Name, IReadOnlyList<string> InvokeRules, InvocationTarget? Target);

/// <summary>
/// Turns what the invoker read into the executor's request (spec 0060, AC-10). Pure: the limits are the stored ones,
/// each lowered to the instance's current <c>Functions:Runs</c> maximum, with <c>Functions:Runs:Cpus</c>; the key is the
/// deployment ID, so a rollback never shares a warm container with another deployment.
/// </summary>
internal static class InvocationPlan
{
    public static RunLimits Effective(RunLimits stored, RunOptions runs)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(runs);
        return new RunLimits(Math.Min(stored.TimeoutMs, runs.MaxTimeoutMs), Math.Min(stored.MemoryMb, runs.MaxMemoryMb),
            Math.Min(stored.Concurrency, runs.MaxConcurrency));
    }

    public static SandboxInvocationRequest Build(ProjectId projectId, InvocationTarget target, IReadOnlyDictionary<string, string> secrets, RunOptions runs,
        SandboxHttpRequest request, IReadOnlyDictionary<string, string>? context = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(request);
        var limits = Effective(target.Limits, runs);
        var env = secrets;
        if (context is { Count: > 0 })
        {
            // Secret names never start ORVANO_ (spec 0060), so the context variables cannot collide with one.
            var merged = new Dictionary<string, string>(secrets, StringComparer.Ordinal);
            foreach (var (name, value) in context)
            {
                merged[name] = value;
            }

            env = merged;
        }

        return new SandboxInvocationRequest(projectId.ToString(), target.ImageId, target.DeploymentId.ToString(),
            new SandboxLimits(limits.MemoryMb, runs.Cpus, limits.TimeoutMs, limits.Concurrency), env, request);
    }

    /// <summary>
    /// The function's context variables (spec 0062, AC-5): the same for every call of a deployment, so warm containers are
    /// reused.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ContextEnv(string apiUrl, ProjectId projectId, string functionName, InvocationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ORVANO_API_URL"] = apiUrl,
            ["ORVANO_PROJECT_ID"] = projectId.ToString(),
            ["ORVANO_FUNCTION"] = functionName,
            ["ORVANO_FUNCTION_ID"] = target.FunctionId.ToString(),
            ["ORVANO_DEPLOYMENT_ID"] = target.DeploymentId.ToString(),
        };
    }

    /// <summary>The wire name of a failure, used as the metric's <c>reason</c> tag and in logs.</summary>
    public static string Name(FunctionInvokeFailure failure) => failure switch
    {
        FunctionInvokeFailure.NotFound => "not_found",
        FunctionInvokeFailure.NotDeployed => "not_deployed",
        FunctionInvokeFailure.SecretsUnavailable => "secrets_unavailable",
        FunctionInvokeFailure.Busy => "busy",
        FunctionInvokeFailure.ExecutorUnavailable => "executor_unavailable",
        _ => "internal",
    };

    /// <summary>The wire name of an executor outcome.</summary>
    public static string Name(SandboxOutcome outcome) => outcome switch
    {
        SandboxOutcome.Ok => "ok",
        SandboxOutcome.Timeout => "timeout",
        SandboxOutcome.OutOfMemory => "out_of_memory",
        SandboxOutcome.Crashed => "crashed",
        SandboxOutcome.StartFailed => "start_failed",
        _ => "response_too_large",
    };

    /// <summary>The failure an executor problem code stands for.</summary>
    public static FunctionInvokeFailure FromProblem(string? code) => code switch
    {
        "sandbox.busy" => FunctionInvokeFailure.Busy,
        "sandbox.docker_unavailable" or "sandbox.docker_too_old" or "sandbox.runtime_unavailable" => FunctionInvokeFailure.ExecutorUnavailable,
        _ => FunctionInvokeFailure.Internal,
    };
}
