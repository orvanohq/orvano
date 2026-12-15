using Orvano.Contracts;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Setup;

/// <summary>
/// The <c>function_runner</c> setup check (spec 0091, AC-12): orvano-executor's own status. The reasons go in order of
/// precedence: the executor first, then Docker, then the runtime.
/// </summary>
internal sealed class RunnerSetupCheck(IExecutorClient executor) : ISetupCheck
{
    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.FunctionRunner];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        SandboxStatus status;
        try
        {
            status = await executor.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.FunctionRunner, "executor_unreachable",
                "Orvano could not reach orvano-executor. Check that the container is running.")];
        }

        return [Judge(status)];
    }

    public static SetupCheckResult Judge(SandboxStatus status)
    {
        const string Id = SetupCheckIds.FunctionRunner;
        if (!status.Docker.Reachable)
        {
            return SetupCheckResult.Attention(Id, "docker_unreachable", "orvano-executor could not reach Docker through the socket proxy.");
        }

        if (!status.Docker.Supported)
        {
            return SetupCheckResult.Attention(Id, "docker_unsupported",
                $"Docker {status.Docker.EngineVersion ?? "(unknown version)"} is too old: functions need Docker 25.0.5 or newer.");
        }

        if (!status.Runtime.Available)
        {
            return SetupCheckResult.Attention(Id, "runtime_missing",
                $"Docker has no runtime named {status.Runtime.Name}. Install it or set the executor's runtime to runc.");
        }

        return SetupCheckResult.Passed(Id, "ready",
            $"orvano-executor reached Docker {status.Docker.EngineVersion ?? "(unknown version)"} through the socket proxy, runtime {status.Runtime.Name}.");
    }
}
