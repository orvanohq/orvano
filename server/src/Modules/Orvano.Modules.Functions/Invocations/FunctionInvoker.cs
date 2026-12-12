using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.Executor;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Secrets;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Invocations;

/// <summary>
/// Runs one call of a deployed function (spec 0060, AC-10): reads the function's limits, its active deployment's image
/// and every project secret in one short transaction behind the project wall, opens the secrets, and sends the executor
/// one <see cref="SandboxInvocationRequest"/>. It holds no transaction during the call, sends every secret or none, and
/// never logs or throws the request: an executor failure is logged by its type and problem code only. Scoped; feature
/// 57 routes HTTP triggers to it.
/// </summary>
internal sealed partial class FunctionInvoker(
    FunctionsDbContext db,
    ISecretProtector protector,
    IExecutorClient executor,
    IOptions<FunctionsOptions> options,
    FunctionsMetrics metrics,
    ILogger<FunctionInvoker> logger)
{
    public async Task<FunctionInvocation> InvokeAsync(ProjectId projectId, string functionName, SandboxHttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(functionName);
        ArgumentNullException.ThrowIfNull(request);
        InvocationTarget? target;
        FunctionId? functionId;
        List<(string Name, byte[] Sealed)> sealedSecrets;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            (functionId, target) = await ReadTargetAsync(connection, raw, projectId, functionName, cancellationToken).ConfigureAwait(false);
            sealedSecrets = target is null ? [] : await SecretStore.ReadAllAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (functionId is null)
        {
            return Refuse(FunctionInvokeFailure.NotFound);
        }

        if (target is null)
        {
            LogNotDeployed(logger, projectId, functionId.Value);
            return Refuse(FunctionInvokeFailure.NotDeployed);
        }

        var secrets = new Dictionary<string, string>(sealedSecrets.Count, StringComparer.Ordinal);
        var scope = SecretScope.ForProject(projectId);
        foreach (var (name, sealedValue) in sealedSecrets)
        {
            try
            {
                var value = await protector.UnprotectAsync(scope, SecretStore.Purpose, sealedValue, name, cancellationToken).ConfigureAwait(false);
                secrets[name] = value.Reveal();
            }
            catch (SecretProtectionException exception)
            {
                // Every secret or none: the call is refused, never sent with some missing.
                LogSecretsUnavailable(logger, projectId, target.FunctionId, target.DeploymentId, exception.Reason.ToString());
                return Refuse(FunctionInvokeFailure.SecretsUnavailable);
            }
        }

        var invocation = InvocationPlan.Build(projectId, target, secrets, options.Value.Runs, request);
        try
        {
            var result = await executor.InvokeAsync(invocation, cancellationToken).ConfigureAwait(false);
            var outcome = InvocationPlan.Name(result.Outcome);
            metrics.Invoked(outcome, result.DurationMs);
            LogInvoked(logger, projectId, target.FunctionId, target.DeploymentId, target.BuildId, outcome, result.DurationMs, result.ColdStart);
            return new FunctionInvocation(result, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ExecutorProblemException exception)
        {
            // The problem's code only: its detail or body could quote the request.
            var failure = InvocationPlan.FromProblem(exception.Problem.Code);
            LogExecutorProblem(logger, projectId, target.FunctionId, target.DeploymentId, exception.Problem.Code, InvocationPlan.Name(failure));
            return Refuse(failure);
        }
        catch (Exception exception)
        {
            // The type only: no message, no stack, nothing that could carry the request.
            var failure = exception is ExecutorUnavailableException or HttpRequestException ? FunctionInvokeFailure.ExecutorUnavailable : FunctionInvokeFailure.Internal;
            LogExecutorFailed(logger, projectId, target.FunctionId, target.DeploymentId, exception.GetType().Name, InvocationPlan.Name(failure));
            return Refuse(failure);
        }
    }

    private FunctionInvocation Refuse(FunctionInvokeFailure failure)
    {
        metrics.InvokeRefused(InvocationPlan.Name(failure));
        return FunctionInvocation.Failed(failure);
    }

    private static async Task<(FunctionId? Function, InvocationTarget? Target)> ReadTargetAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction raw,
        ProjectId projectId, string functionName, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT f.id, f.timeout_ms, f.memory_mb, f.concurrency, d.id, d.build_id, b.image_id
              FROM functions.functions f
              LEFT JOIN functions.deployments d ON d.function_id = f.id AND d.active
              LEFT JOIN functions.builds b ON b.id = d.build_id
             WHERE f.project_id = $1 AND f.name = $2
            """, connection, raw, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(functionName));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (null, null);
        }

        var functionId = FunctionId.From(reader.GetGuid(0));
        if (reader.IsDBNull(4) || reader.IsDBNull(6))
        {
            return (functionId, null);
        }

        return (functionId, new InvocationTarget(functionId, new RunLimits(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)),
            DeploymentId.From(reader.GetGuid(4)), BuildId.From(reader.GetGuid(5)), reader.GetString(6)));
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Invocation of function {FunctionId} in project {ProjectId}, deployment {DeploymentId} (build {BuildId}): {Outcome} in {DurationMs} ms, cold {ColdStart}")]
    private static partial void LogInvoked(ILogger logger, ProjectId projectId, FunctionId functionId, DeploymentId deploymentId, BuildId buildId, string outcome,
        long durationMs, bool coldStart);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invocation of function {FunctionId} in project {ProjectId} refused: not_deployed")]
    private static partial void LogNotDeployed(ILogger logger, ProjectId projectId, FunctionId functionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Invocation of function {FunctionId} in project {ProjectId}, deployment {DeploymentId}, refused: a secret did not open ({SecretFailure})")]
    private static partial void LogSecretsUnavailable(ILogger logger, ProjectId projectId, FunctionId functionId, DeploymentId deploymentId, string secretFailure);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Invocation of function {FunctionId} in project {ProjectId}, deployment {DeploymentId}: the executor answered {Code} ({Reason})")]
    private static partial void LogExecutorProblem(ILogger logger, ProjectId projectId, FunctionId functionId, DeploymentId deploymentId, string code, string reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Invocation of function {FunctionId} in project {ProjectId}, deployment {DeploymentId}: the executor call failed with {ExceptionType} ({Reason})")]
    private static partial void LogExecutorFailed(ILogger logger, ProjectId projectId, FunctionId functionId, DeploymentId deploymentId, string exceptionType,
        string reason);
}
