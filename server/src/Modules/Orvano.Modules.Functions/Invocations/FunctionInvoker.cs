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
    /// <summary>
    /// The spec 0060 call: find, open every secret, run, in one step. Kept for direct callers; the call path of spec 0062
    /// runs the same steps one by one, with its rule and caps between them.
    /// </summary>
    public async Task<FunctionInvocation> InvokeAsync(ProjectId projectId, string functionName, SandboxHttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(functionName);
        ArgumentNullException.ThrowIfNull(request);
        var found = await FindAsync(projectId, functionName, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return Refuse(FunctionInvokeFailure.NotFound);
        }

        if (found.Target is not { } target)
        {
            LogNotDeployed(logger, projectId, found.FunctionId);
            return Refuse(FunctionInvokeFailure.NotDeployed);
        }

        var secrets = await OpenSecretsAsync(projectId, target, cancellationToken).ConfigureAwait(false);
        if (secrets is null)
        {
            return Refuse(FunctionInvokeFailure.SecretsUnavailable);
        }

        return await RunAsync(projectId, target, InvocationPlan.Build(projectId, target, secrets, options.Value.Runs, request), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The function by name with its invoke rule and its call target (spec 0062, AC-2), read in one short transaction behind
    /// the project wall; null when the project has no such function (an unknown project included). Opens nothing.
    /// </summary>
    public async Task<FoundFunction?> FindAsync(ProjectId projectId, string functionName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(functionName);
        if (!FunctionName.IsValid(functionName))
        {
            return null;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var found = await ReadTargetAsync(connection, raw, projectId, functionName, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <summary>
    /// The function by ID with its call target (spec 0064: a trigger fires its function by ID), read like <see cref="FindAsync"/>;
    /// null when the project has no such function.
    /// </summary>
    public async Task<FoundFunction?> FindByIdAsync(ProjectId projectId, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var found = await ReadTargetAsync(connection, raw, projectId, null, functionId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <summary>
    /// Every project secret, opened (spec 0060, AC-10): all or none. Null when one did not open, which is logged by its reason
    /// only and refuses the call.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> OpenSecretsAsync(ProjectId projectId, InvocationTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        List<(string Name, byte[] Sealed)> sealedSecrets;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            sealedSecrets = await SecretStore.ReadAllAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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
                return null;
            }
        }

        return secrets;
    }

    /// <summary>Sends one prepared invocation to the executor and maps what comes back; never throws the request.</summary>
    public async Task<FunctionInvocation> RunAsync(ProjectId projectId, InvocationTarget target, SandboxInvocationRequest invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(invocation);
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

    /// <summary>Counts a call refused before the executor (spec 0060's metric).</summary>
    public FunctionInvocation Refuse(FunctionInvokeFailure failure)
    {
        metrics.InvokeRefused(InvocationPlan.Name(failure));
        return FunctionInvocation.Failed(failure);
    }

    /// <summary>Logs a function with no active deployment, by IDs only.</summary>
    public void NotDeployed(ProjectId projectId, FunctionId functionId) => LogNotDeployed(logger, projectId, functionId);

    private static async Task<FoundFunction?> ReadTargetAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction raw,
        ProjectId projectId, string? functionName, FunctionId? byId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT f.id, f.timeout_ms, f.memory_mb, f.concurrency, d.id, d.build_id, b.image_id, f.invoke_rules, f.name
              FROM functions.functions f
              LEFT JOIN functions.deployments d ON d.function_id = f.id AND d.active
              LEFT JOIN functions.builds b ON b.id = d.build_id
             WHERE f.project_id = $1 AND (f.name = $2 OR f.id = $3)
            """, connection, raw, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(functionName),
            new Npgsql.NpgsqlParameter { Value = byId is { } id ? id.Value : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var functionId = FunctionId.From(reader.GetGuid(0));
        var rules = reader.GetFieldValue<string[]>(7);
        functionName = reader.GetString(8);
        if (reader.IsDBNull(4) || reader.IsDBNull(6))
        {
            return new FoundFunction(functionId, functionName, rules, null);
        }

        return new FoundFunction(functionId, functionName, rules, new InvocationTarget(functionId,
            new RunLimits(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)), DeploymentId.From(reader.GetGuid(4)), BuildId.From(reader.GetGuid(5)),
            reader.GetString(6)));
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
