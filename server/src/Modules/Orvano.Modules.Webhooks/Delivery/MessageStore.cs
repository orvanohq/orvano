using Npgsql;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>An open message as the lane picks it: what the next try sends and how it counts.</summary>
internal sealed record OpenMessage(
    WebhookMessageId Id, WebhookId EndpointId, string EventType, string Body, bool Test, int AttemptCount, string NextTrigger, DateTimeOffset CreatedAt);

/// <summary>A message as the log shows it (spec 0058, AC-9), without its body.</summary>
internal sealed record StoredMessage(
    WebhookMessageId Id,
    WebhookId EndpointId,
    EventId EventId,
    string EventType,
    bool Test,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? ResponseStatus,
    string? Error,
    int? DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt)
{
    /// <summary>Whether the message still has a try to come.</summary>
    public bool IsOpen => Status is MessageStates.Pending or MessageStates.Retrying;
}

/// <summary>A message's state after one try (spec 0058, "Record").</summary>
internal sealed record MessageState(
    string Status, int? ResponseStatus, string? Error, int? DurationMs, DateTimeOffset? NextAttemptAt, string? NextTrigger, DateTimeOffset? CompletedAt);

/// <summary>The message statuses and triggers of spec 0058.</summary>
internal static class MessageStates
{
    public const string Pending = "pending";
    public const string Retrying = "retrying";

    public const string First = "first";
    public const string Retry = "retry";
    public const string Replay = "replay";

    /// <summary>The five statuses, in the order the docs list them.</summary>
    public static IReadOnlyList<string> All { get; } = [Pending, Retrying, DeliveryOutcome.Succeeded, DeliveryOutcome.Failed, DeliveryOutcome.Canceled];

    /// <summary>The most tries one message holds (AC-8).</summary>
    public const int MaxAttempts = 20;
}

/// <summary>
/// Reads and writes <c>webhooks.messages</c> in the caller's transaction, behind the project wall. A named exception to
/// the outbox rule (spec 0057, AC-22; spec 0058, AC-22): recording, updating and trimming write no event and no audit row.
/// </summary>
internal static class MessageStore
{
    /// <summary>Rows deleted per trim transaction.</summary>
    public const int TrimBatchSize = 1_000;

    private const string Open = "status IN ('pending', 'retrying')";

    private const string Final = "status IN ('succeeded', 'failed', 'canceled')";

    private const string ListColumns =
        "id, endpoint_id, event_id, event_type, test, status, attempt_count, next_attempt_at, response_status, error, duration_ms, created_at, completed_at";

    /// <summary>
    /// Records one message, open with its first try due at <paramref name="createdAt"/>, or failed at once with
    /// <paramref name="backlogError"/>; false when the endpoint already has one for the event (a repeat).
    /// </summary>
    public static async Task<bool> InsertAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, WebhookId endpointId, EventId eventId,
        string eventType, string body, DateTimeOffset createdAt, string? backlogError, bool test, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO webhooks.messages (id, project_id, endpoint_id, event_id, event_type, body, status, error, created_at, completed_at,
                test, attempt_count, next_attempt_at, next_trigger)
            VALUES ($1, $2, $3, $4, $5, $6, CASE WHEN $7::text IS NULL THEN 'pending' ELSE 'failed' END, $7, $8, CASE WHEN $7::text IS NULL THEN NULL ELSE $8 END,
                $9, 0, CASE WHEN $7::text IS NULL THEN $8 END, CASE WHEN $7::text IS NULL THEN 'first' END)
            ON CONFLICT (endpoint_id, event_id) DO NOTHING
            RETURNING id
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(eventId.Value));
        command.Parameters.Add(WebhooksSql.Text(eventType));
        command.Parameters.Add(WebhooksSql.Text(body));
        command.Parameters.Add(WebhooksSql.Text(backlogError));
        command.Parameters.Add(WebhooksSql.Time(createdAt));
        command.Parameters.Add(WebhooksSql.Boolean(test));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>How many open messages the endpoint holds, for the cap (spec 0057, AC-20).</summary>
    public static async Task<int> CountOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*)::int FROM webhooks.messages WHERE project_id = $1 AND endpoint_id = $2 AND {Open}", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>The endpoint's first open message due at <paramref name="now"/>, by due time, then age; tests only when <paramref name="testsOnly"/>.</summary>
    public static async Task<OpenMessage?> PickAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, DateTimeOffset now, bool testsOnly, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT id, endpoint_id, event_type, body, test, attempt_count, next_trigger, created_at
            FROM webhooks.messages
            WHERE project_id = $1 AND endpoint_id = $2 AND {Open} AND next_attempt_at <= $3 AND (NOT $4 OR test)
            ORDER BY next_attempt_at, created_at, id
            LIMIT 1
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Time(now));
        command.Parameters.Add(WebhooksSql.Boolean(testsOnly));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new OpenMessage(WebhookMessageId.From(reader.GetGuid(0)), WebhookId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3),
                reader.GetBoolean(4), reader.GetInt32(5), reader.GetString(6), WebhooksSql.Timestamp(reader, 7))
            : null;
    }

    /// <summary>Marks a try in flight until <paramref name="until"/>, so a turn off leaves the message to its record step.</summary>
    public static async Task MarkSendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, DateTimeOffset until, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE webhooks.messages SET sending_until = $3 WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Time(until));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records try <paramref name="attemptCount"/> plus one: only when the message is still open with the count the lane
    /// read, so a try sent twice is recorded once. False when nothing matched.
    /// </summary>
    public static async Task<bool> RecordAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, int attemptCount, MessageState state, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE webhooks.messages
            SET status = $4, response_status = $5, error = $6, duration_ms = $7, attempt_count = $3 + 1, next_attempt_at = $8, next_trigger = $9,
                completed_at = $10, sending_until = NULL
            WHERE project_id = $1 AND id = $2 AND attempt_count = $3 AND {Open}
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Integer(attemptCount));
        command.Parameters.Add(WebhooksSql.Text(state.Status));
        command.Parameters.Add(WebhooksSql.Integer(state.ResponseStatus));
        command.Parameters.Add(WebhooksSql.Text(state.Error));
        command.Parameters.Add(WebhooksSql.Integer(state.DurationMs));
        command.Parameters.Add(WebhooksSql.NullableTime(state.NextAttemptAt));
        command.Parameters.Add(WebhooksSql.Text(state.NextTrigger));
        command.Parameters.Add(WebhooksSql.NullableTime(state.CompletedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Cancels the endpoint's open messages that are not tests and have no try in flight (<c>endpoint_disabled</c>);
    /// answers how many.
    /// </summary>
    public static async Task<int> CancelOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE webhooks.messages
            SET status = 'canceled', error = 'endpoint_disabled', completed_at = $3, next_attempt_at = NULL, next_trigger = NULL, sending_until = NULL
            WHERE project_id = $1 AND endpoint_id = $2 AND {Open} AND NOT test AND (sending_until IS NULL OR sending_until <= $3)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page of the endpoint's messages, newest first, optionally of one status (AC-9).</summary>
    public static async Task<IReadOnlyList<StoredMessage>> ListAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, string? status,
        (DateTimeOffset At, Guid Id)? before, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {ListColumns}
            FROM webhooks.messages
            WHERE project_id = $1 AND endpoint_id = $2 AND ($3::text IS NULL OR status = $3)
                AND ($4::timestamptz IS NULL OR (created_at, id) < ($4, $5))
            ORDER BY created_at DESC, id DESC
            LIMIT $6
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Text(status));
        command.Parameters.Add(WebhooksSql.NullableTime(before?.At));
        command.Parameters.Add(WebhooksSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(WebhooksSql.Integer(limit));
        var rows = new List<StoredMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>One message of the endpoint with its body, or null; <paramref name="forUpdate"/> locks the row.</summary>
    public static async Task<(StoredMessage Message, string Body)?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, WebhookMessageId id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {ListColumns}, body
            FROM webhooks.messages
            WHERE project_id = $1 AND endpoint_id = $2 AND id = $3
            {(forUpdate ? "FOR UPDATE" : "")}
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (Read(reader), reader.GetString(13)) : null;
    }

    /// <summary>Reopens one final message for a single <c>replay</c> try due at <paramref name="now"/> (AC-10).</summary>
    public static async Task ReopenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE webhooks.messages
            SET status = 'pending', next_trigger = 'replay', next_attempt_at = $3, completed_at = NULL, sending_until = NULL
            WHERE project_id = $1 AND id = $2 AND {Final}
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How many of the endpoint's <c>failed</c> and <c>canceled</c> messages that are not tests, made in
    /// [<paramref name="since"/>, <paramref name="until"/>) with room for one more try, recover would match (AC-11).
    /// </summary>
    public static async Task<int> CountRecoverableAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT count(*)::int FROM webhooks.messages
            WHERE project_id = $1 AND endpoint_id = $2 AND status IN ('failed', 'canceled') AND NOT test
                AND created_at >= $3 AND created_at < $4 AND attempt_count < {MessageStates.MaxAttempts}
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Time(since));
        command.Parameters.Add(WebhooksSql.Time(until));
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>Reopens the oldest <paramref name="count"/> messages <see cref="CountRecoverableAsync"/> matches; answers how many.</summary>
    public static async Task<int> RecoverAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, DateTimeOffset since, DateTimeOffset until,
        int count, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return 0;
        }

        await using var command = new NpgsqlCommand($"""
            UPDATE webhooks.messages
            SET status = 'pending', next_trigger = 'replay', next_attempt_at = $6, completed_at = NULL, sending_until = NULL
            WHERE id IN (
                SELECT id FROM webhooks.messages
                WHERE project_id = $1 AND endpoint_id = $2 AND status IN ('failed', 'canceled') AND NOT test
                    AND created_at >= $3 AND created_at < $4 AND attempt_count < {MessageStates.MaxAttempts}
                ORDER BY created_at, id
                LIMIT $5
                FOR UPDATE)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Time(since));
        command.Parameters.Add(WebhooksSql.Time(until));
        command.Parameters.Add(WebhooksSql.Integer(count));
        command.Parameters.Add(WebhooksSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The endpoint's test messages made after <paramref name="since"/>: how many, and the oldest one's time (AC-12).</summary>
    public static async Task<(int Count, DateTimeOffset? Oldest)> CountTestsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId endpointId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*)::int, min(created_at) FROM webhooks.messages
            WHERE project_id = $1 AND endpoint_id = $2 AND test AND created_at > $3
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(endpointId.Value));
        command.Parameters.Add(WebhooksSql.Time(since));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt32(0), WebhooksSql.NullableTime(reader, 1));
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> final messages that ended before <paramref name="cutOff"/>, with their attempts (AC-8), never one replayed while the delete waited for it.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset cutOff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            DELETE FROM webhooks.messages WHERE id IN (
                SELECT id FROM webhooks.messages WHERE project_id = $1 AND {Final} AND completed_at < $2 LIMIT $3)
              AND {Final} AND completed_at < $2
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Time(cutOff));
        command.Parameters.Add(WebhooksSql.Integer(TrimBatchSize));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends every open message due before <paramref name="overdueBefore"/> <c>failed</c> with <c>internal</c> (AC-5), but
    /// not one with a try in flight, whose record step ends it.
    /// </summary>
    public static async Task<int> SweepOverdueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset overdueBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE webhooks.messages
            SET status = 'failed', error = 'internal', completed_at = $3, next_attempt_at = NULL, next_trigger = NULL, sending_until = NULL
            WHERE project_id = $1 AND {Open} AND next_attempt_at < $2 AND (sending_until IS NULL OR sending_until <= $3)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Time(overdueBefore));
        command.Parameters.Add(WebhooksSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The project's endpoints with an open message due before <paramref name="dueBefore"/> and no live lease at <paramref name="now"/> (AC-5).</summary>
    public static async Task<IReadOnlyList<WebhookId>> StrandedEndpointsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset dueBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT e.id FROM webhooks.endpoints e
            WHERE e.project_id = $1 AND (e.dispatch_until IS NULL OR e.dispatch_until <= $3)
                AND EXISTS (SELECT 1 FROM webhooks.messages m WHERE m.endpoint_id = e.id AND m.status IN ('pending', 'retrying') AND m.next_attempt_at < $2)
            ORDER BY e.id
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Time(dueBefore));
        command.Parameters.Add(WebhooksSql.Time(now));
        var ids = new List<WebhookId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(WebhookId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    private static StoredMessage Read(NpgsqlDataReader reader) => new(
        WebhookMessageId.From(reader.GetGuid(0)),
        WebhookId.From(reader.GetGuid(1)),
        EventId.From(reader.GetGuid(2)),
        reader.GetString(3),
        reader.GetBoolean(4),
        reader.GetString(5),
        reader.GetInt32(6),
        WebhooksSql.NullableTime(reader, 7),
        WebhooksSql.NullableInt(reader, 8),
        WebhooksSql.NullableString(reader, 9),
        WebhooksSql.NullableInt(reader, 10),
        WebhooksSql.Timestamp(reader, 11),
        WebhooksSql.NullableTime(reader, 12));
}
