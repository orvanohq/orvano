using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Runs;

/// <summary>A run to record (spec 0062, AC-11).</summary>
internal sealed record RunToRecord(
    RunId Id,
    ProjectId ProjectId,
    FunctionId FunctionId,
    DeploymentId? DeploymentId,
    RunId? ParentRunId,
    CallTrigger Trigger,
    TriggerId? TriggerId,
    string CallerType,
    Guid? CallerId,
    string Method,
    int Depth,
    RequestId RequestId,
    string Outcome,
    int? Status,
    long DurationMs,
    bool ColdStart,
    DateTimeOffset StartedAt,
    string LogsJson,
    int LogsDropped,
    bool LogsComplete);

/// <summary>
/// <c>functions.runs</c> with raw SQL behind the project wall. Writing and trimming runs is a named exception to the outbox rule
/// (spec 0062, AC-11): no event, no audit row.
/// </summary>
internal static class RunStore
{
    private const string Columns =
        "r.id, r.function_id, r.deployment_id, r.parent_run_id, r.trigger, r.caller_type, r.caller_id, r.method, r.depth, r.request_id, r.outcome, r.status, r.duration_ms, r.cold_start, r.started_at, r.trigger_id";

    /// <summary>Writes one run in its own short transaction on <paramref name="database"/>.</summary>
    public static async Task InsertAsync(NpgsqlDataSource database, RunToRecord run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(run);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await InsertAsync(connection, transaction, run, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The run of a triggered try refused before the executor (spec 0064, AC-14): <c>not_deployed</c>, <c>secrets_unavailable</c> or
    /// <c>depth_exceeded</c>, caller <c>system</c>, method <c>POST</c>, no duration, no logs.
    /// </summary>
    public static RunToRecord Refusal(ProjectId projectId, FunctionId functionId, DeploymentId? deploymentId, RunId? parentRunId, CallTrigger trigger,
        TriggerId triggerId, int depth, string outcome, DateTimeOffset now) =>
        new(RunId.New(), projectId, functionId, deploymentId, parentRunId, trigger, triggerId, "system", null, "POST", depth, RequestId.New(), outcome, null, 0, false,
            now, "[]", 0, true);

    /// <summary>Writes one run in the caller's open transaction (the trigger consumer's refusals).</summary>
    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunToRecord run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        await FunctionsSql.UseProjectAsync(connection, transaction, run.ProjectId, cancellationToken).ConfigureAwait(false);
        await using (var insert = FunctionsSql.Command("""
            INSERT INTO functions.runs (id, project_id, function_id, deployment_id, parent_run_id, trigger, caller_type, caller_id, method, depth, request_id,
                                        outcome, status, duration_ms, cold_start, started_at, logs, logs_dropped, logs_complete, trigger_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20)
            """, connection, transaction,
            FunctionsSql.Uuid(run.Id.Value), FunctionsSql.Uuid(run.ProjectId.Value), FunctionsSql.Uuid(run.FunctionId.Value), NullableUuid(run.DeploymentId?.Value),
            NullableUuid(run.ParentRunId?.Value), FunctionsSql.Text(CallTriggers.Name(run.Trigger)), FunctionsSql.Text(run.CallerType), NullableUuid(run.CallerId),
            FunctionsSql.Text(run.Method), new NpgsqlParameter { Value = (short)run.Depth, NpgsqlDbType = NpgsqlDbType.Smallint },
            FunctionsSql.Uuid(run.RequestId.Value), FunctionsSql.Text(run.Outcome),
            new NpgsqlParameter { Value = run.Status is { } s ? s : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer },
            FunctionsSql.Long(run.DurationMs), FunctionsSql.Bool(run.ColdStart), FunctionsSql.Time(run.StartedAt),
            new NpgsqlParameter { Value = run.LogsJson, NpgsqlDbType = NpgsqlDbType.Jsonb }, FunctionsSql.Int(run.LogsDropped), FunctionsSql.Bool(run.LogsComplete),
            NullableUuid(run.TriggerId?.Value)))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One page of a function's runs, newest first by start then ID, after the given keys.</summary>
    public static async Task<List<FunctionRun>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, string? outcome,
        DateTimeOffset? afterStartedAt, Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            SELECT {Columns} FROM functions.runs r
             WHERE r.function_id = $1 AND ($2::text IS NULL OR r.outcome = $2)
               AND ($3::timestamptz IS NULL OR (r.started_at, r.id) < ($3, $4::uuid))
             ORDER BY r.started_at DESC, r.id DESC LIMIT $5
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value), FunctionsSql.Text(outcome), FunctionsSql.Time(afterStartedAt),
            NullableUuid(afterId), FunctionsSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var runs = new List<FunctionRun>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(Read(reader));
        }

        return runs;
    }

    /// <summary>One run of the function with its logs, or null.</summary>
    public static async Task<FunctionRunDetail?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, RunId runId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            SELECT {Columns}, r.logs::text, r.logs_dropped, r.logs_complete FROM functions.runs r WHERE r.function_id = $1 AND r.id = $2
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value), FunctionsSql.Uuid(runId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var run = Read(reader);
        return FunctionRunDetail.Of(run, Logs(reader.GetString(16)), reader.GetInt32(17), reader.GetBoolean(18));
    }

    /// <summary>
    /// Deletes one batch of a project's runs past retention or past the per function and per project counts (AC-15); the number
    /// deleted.
    /// </summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset before,
        int maxPerFunction, int maxPerProject, int batch, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            DELETE FROM functions.runs WHERE id IN (
                SELECT id FROM (
                    SELECT id, started_at,
                           row_number() OVER (PARTITION BY function_id ORDER BY started_at DESC, id DESC) AS in_function,
                           row_number() OVER (ORDER BY started_at DESC, id DESC) AS in_project
                      FROM functions.runs WHERE project_id = $1) ranked
                 WHERE started_at < $2 OR in_function > $3 OR in_project > $4
                 LIMIT $5)
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Time(before), FunctionsSql.Int(maxPerFunction), FunctionsSql.Int(maxPerProject),
            FunctionsSql.Int(batch));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static FunctionRun Read(NpgsqlDataReader r) => new(
        RunId.From(r.GetGuid(0)), FunctionId.From(r.GetGuid(1)), r.IsDBNull(2) ? null : DeploymentId.From(r.GetGuid(2)), r.IsDBNull(3) ? null : RunId.From(r.GetGuid(3)),
        r.GetString(4), r.IsDBNull(15) ? null : TriggerId.From(r.GetGuid(15)), r.GetString(5), r.IsDBNull(6) ? null : CallHeaders.CallerIdText(r.GetString(5), r.GetGuid(6)), r.GetString(7), r.GetInt16(8),
        RequestId.From(r.GetGuid(9)), r.GetString(10), r.IsDBNull(11) ? null : r.GetInt32(11), r.GetInt64(12), r.GetBoolean(13), r.GetFieldValue<DateTimeOffset>(14));

    private static List<FunctionRunLog> Logs(string json)
    {
        using var document = JsonDocument.Parse(json);
        var logs = new List<FunctionRunLog>();
        foreach (var line in document.RootElement.EnumerateArray())
        {
            var fields = line.GetProperty("fields");
            logs.Add(new FunctionRunLog(line.GetProperty("at").GetDateTimeOffset(), line.GetProperty("stream").GetString()!, line.GetProperty("level").GetString()!,
                line.GetProperty("message").GetString()!, fields.ValueKind == JsonValueKind.Object ? new RunLogFields(fields.Clone()) : null));
        }

        return logs;
    }

    private static NpgsqlParameter NullableUuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };
}
