using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>A queued event firing (spec 0064, AC-7, AC-8): what its job sends.</summary>
internal sealed record TriggerFiring(Guid Id, ProjectId ProjectId, TriggerId TriggerId, EventId EventId, string EventType, int Depth, RunId? ParentRunId, string Body);

/// <summary>An enabled event trigger as the consumer matches it, with its queued firings.</summary>
internal sealed record EventTriggerTarget(TriggerId Id, FunctionId FunctionId, IReadOnlyList<string> Events, DateTimeOffset ArmedAt, long Pending);

/// <summary>
/// <c>functions.triggers</c> and <c>functions.trigger_firings</c> with raw SQL behind the project wall (spec 0064). Firing rows and the
/// dropped counter are a named exception to the outbox rule (AC-18): no event, no audit row.
/// </summary>
internal static class TriggerStore
{
    private const string Columns =
        "t.id, t.project_id, t.function_id, f.name, t.kind, t.events, t.cron, t.time_zone, t.description, t.enabled, t.armed_at, t.dropped_firings, t.created_at, t.updated_at";

    /// <summary>A function's triggers, oldest first by creation then ID.</summary>
    public static async Task<List<TriggerRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            SELECT {Columns} FROM functions.triggers t JOIN functions.functions f ON f.id = t.function_id
             WHERE t.function_id = $1 ORDER BY t.created_at, t.id
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One trigger of the function, optionally locked.</summary>
    public static async Task<TriggerRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, TriggerId triggerId,
        CancellationToken cancellationToken, string lockClause = "")
    {
        await using var command = FunctionsSql.Command($"""
            SELECT {Columns} FROM functions.triggers t JOIN functions.functions f ON f.id = t.function_id
             WHERE t.id = $1 AND t.function_id = $2 {(lockClause.Length > 0 ? "FOR UPDATE OF t" : "")}
            """, connection, transaction, FunctionsSql.Uuid(triggerId.Value), FunctionsSql.Uuid(functionId.Value));
        return (await ReadAllAsync(command, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>One trigger by ID alone, in the project already set on the transaction (the fire jobs).</summary>
    public static async Task<TriggerRow?> FindByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerId triggerId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            SELECT {Columns} FROM functions.triggers t JOIN functions.functions f ON f.id = t.function_id WHERE t.id = $1
            """, connection, transaction, FunctionsSql.Uuid(triggerId.Value));
        return (await ReadAllAsync(command, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>The counts the limits check (AC-3): this function's triggers, the project's, and the project's cron triggers.</summary>
    public static async Task<(long Function, long Project, long Cron)> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT count(*) FILTER (WHERE function_id = $2), count(*), count(*) FILTER (WHERE kind = 'cron')
              FROM functions.triggers WHERE project_id = $1
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerRow trigger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        await using var command = FunctionsSql.Command("""
            INSERT INTO functions.triggers (id, project_id, function_id, kind, events, cron, time_zone, description, enabled, armed_at, dropped_firings, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, 0, $11, $11)
            """, connection, transaction, FunctionsSql.Uuid(trigger.Id.Value), FunctionsSql.Uuid(trigger.ProjectId.Value), FunctionsSql.Uuid(trigger.FunctionId.Value),
            FunctionsSql.Text(trigger.Kind), NullableTextArray(trigger.Events), FunctionsSql.Text(trigger.Cron), FunctionsSql.Text(trigger.TimeZone),
            FunctionsSql.Text(trigger.Description), FunctionsSql.Bool(trigger.Enabled), FunctionsSql.Time(trigger.ArmedAt), FunctionsSql.Time(trigger.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerRow trigger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        await using var command = FunctionsSql.Command("""
            UPDATE functions.triggers SET events = $2, cron = $3, time_zone = $4, description = $5, enabled = $6, armed_at = $7, updated_at = $8 WHERE id = $1
            """, connection, transaction, FunctionsSql.Uuid(trigger.Id.Value), NullableTextArray(trigger.Events), FunctionsSql.Text(trigger.Cron),
            FunctionsSql.Text(trigger.TimeZone), FunctionsSql.Text(trigger.Description), FunctionsSql.Bool(trigger.Enabled), FunctionsSql.Time(trigger.ArmedAt),
            FunctionsSql.Time(trigger.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a trigger; its firings go by the foreign key cascade.</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerId triggerId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("DELETE FROM functions.triggers WHERE id = $1", connection, transaction, FunctionsSql.Uuid(triggerId.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The cron triggers of a function, or of the whole project when <paramref name="functionId"/> is null, whose schedules must go.</summary>
    public static async Task<List<TriggerId>> CronIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, FunctionId? functionId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT id FROM functions.triggers WHERE project_id = $1 AND kind = 'cron' AND ($2::uuid IS NULL OR function_id = $2) ORDER BY id
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), NullableUuid(functionId?.Value));
        var ids = new List<TriggerId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(TriggerId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    /// <summary>Each trigger's newest run (AC-4): one read on the partial index per trigger.</summary>
    public static async Task<Dictionary<TriggerId, FunctionTriggerLastRun>> LastRunsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<TriggerId> triggers, CancellationToken cancellationToken)
    {
        var result = new Dictionary<TriggerId, FunctionTriggerLastRun>();
        if (triggers.Count == 0)
        {
            return result;
        }

        await using var command = FunctionsSql.Command("""
            SELECT t.id, r.id, r.outcome, r.started_at
              FROM unnest($1::uuid[]) AS t(id)
              CROSS JOIN LATERAL (
                SELECT id, outcome, started_at FROM functions.runs WHERE trigger_id = t.id ORDER BY started_at DESC, id DESC LIMIT 1) r
            """, connection, transaction,
            new NpgsqlParameter { Value = triggers.Select(t => t.Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[TriggerId.From(reader.GetGuid(0))] = new FunctionTriggerLastRun(RunId.From(reader.GetGuid(1)), reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3));
        }

        return result;
    }

    /// <summary>The project's enabled event triggers with their queued firings (AC-7, AC-12).</summary>
    public static async Task<List<EventTriggerTarget>> ListEventTargetsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT t.id, t.function_id, t.events, t.armed_at,
                   (SELECT count(*) FROM functions.trigger_firings f WHERE f.trigger_id = t.id)
              FROM functions.triggers t
             WHERE t.project_id = $1 AND t.kind = 'event' AND t.enabled
             ORDER BY t.created_at, t.id
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value));
        var targets = new List<EventTriggerTarget>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            targets.Add(new EventTriggerTarget(TriggerId.From(reader.GetGuid(0)), FunctionId.From(reader.GetGuid(1)), reader.GetFieldValue<string[]>(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt64(4)));
        }

        return targets;
    }

    /// <summary>The project's queued firings (AC-12).</summary>
    public static async Task<long> PendingInProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT count(*) FROM functions.trigger_firings WHERE project_id = $1", connection, transaction,
            FunctionsSql.Uuid(projectId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <summary>Stores one firing; false when the trigger already has one for this event (a second consumer pass).</summary>
    public static async Task<bool> InsertFiringAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerFiring firing, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(firing);
        await using var command = FunctionsSql.Command("""
            INSERT INTO functions.trigger_firings (id, project_id, trigger_id, event_id, event_type, depth, parent_run_id, body, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (trigger_id, event_id) DO NOTHING
            """, connection, transaction, FunctionsSql.Uuid(firing.Id), FunctionsSql.Uuid(firing.ProjectId.Value), FunctionsSql.Uuid(firing.TriggerId.Value),
            FunctionsSql.Uuid(firing.EventId.Value), FunctionsSql.Text(firing.EventType),
            new NpgsqlParameter { Value = (short)firing.Depth, NpgsqlDbType = NpgsqlDbType.Smallint }, NullableUuid(firing.ParentRunId?.Value),
            FunctionsSql.Text(firing.Body), FunctionsSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Whether the trigger already holds a firing for this event (a second consumer pass adds nothing).</summary>
    public static async Task<bool> HasFiringAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerId triggerId, EventId eventId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT EXISTS (SELECT 1 FROM functions.trigger_firings WHERE trigger_id = $1 AND event_id = $2)",
            connection, transaction, FunctionsSql.Uuid(triggerId.Value), FunctionsSql.Uuid(eventId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>One firing by ID, in the project already set on the transaction.</summary>
    public static async Task<TriggerFiring?> FindFiringAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid firingId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT id, project_id, trigger_id, event_id, event_type, depth, parent_run_id, body FROM functions.trigger_firings WHERE id = $1
            """, connection, transaction, FunctionsSql.Uuid(firingId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new TriggerFiring(reader.GetGuid(0), ProjectId.From(reader.GetGuid(1)), TriggerId.From(reader.GetGuid(2)), EventId.From(reader.GetGuid(3)),
            reader.GetString(4), reader.GetInt16(5), reader.IsDBNull(6) ? null : RunId.From(reader.GetGuid(6)), reader.GetString(7));
    }

    public static async Task DeleteFiringAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid firingId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("DELETE FROM functions.trigger_firings WHERE id = $1", connection, transaction, FunctionsSql.Uuid(firingId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Counts a firing dropped for backlog on its trigger (AC-12).</summary>
    public static async Task AddDroppedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TriggerId triggerId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command(
            "UPDATE functions.triggers SET dropped_firings = dropped_firings + 1, last_dropped_at = $2 WHERE id = $1", connection, transaction,
            FunctionsSql.Uuid(triggerId.Value), FunctionsSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes up to <paramref name="batch"/> of the project's firings made before <paramref name="before"/> (AC-17).</summary>
    public static async Task<int> TrimFiringsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset before, int batch,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            DELETE FROM functions.trigger_firings WHERE id IN (
              SELECT id FROM functions.trigger_firings WHERE project_id = $1 AND created_at < $2 ORDER BY created_at LIMIT $3)
            """, connection, transaction, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Time(before), FunctionsSql.Int(batch));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<TriggerRow>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<TriggerRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new TriggerRow(
                TriggerId.From(reader.GetGuid(0)),
                ProjectId.From(reader.GetGuid(1)),
                FunctionId.From(reader.GetGuid(2)),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<string[]>(5),
                FunctionsSql.TextOrNull(reader, 6),
                FunctionsSql.TextOrNull(reader, 7),
                FunctionsSql.TextOrNull(reader, 8),
                reader.GetBoolean(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.GetInt64(11),
                reader.GetFieldValue<DateTimeOffset>(12),
                reader.GetFieldValue<DateTimeOffset>(13)));
        }

        return rows;
    }

    private static NpgsqlParameter NullableUuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter NullableTextArray(IReadOnlyList<string>? value) =>
        new() { Value = value is null ? DBNull.Value : value.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };
}
