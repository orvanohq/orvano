using Npgsql;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>A message as the deliver job reads it.</summary>
internal sealed record PendingMessage(WebhookMessageId Id, WebhookId EndpointId, string EventType, string Body, string Status);

/// <summary>
/// Reads and writes <c>webhooks.messages</c> in the caller's transaction, behind the project wall. A named exception to
/// the outbox rule (spec 0057, AC-22): no event and no audit row.
/// </summary>
internal static class MessageStore
{
    /// <summary>Rows deleted per trim transaction.</summary>
    public const int TrimBatchSize = 1_000;

    /// <summary>Records one message; false when the endpoint already has one for the event (a repeat).</summary>
    public static async Task<bool> InsertAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, WebhookId endpointId, EventId eventId,
        string eventType, string body, DateTimeOffset createdAt, string? backlogError, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO webhooks.messages (id, project_id, endpoint_id, event_id, event_type, body, status, error, created_at, completed_at)
            VALUES ($1, $2, $3, $4, $5, $6, CASE WHEN $7::text IS NULL THEN 'pending' ELSE 'failed' END, $7, $8, CASE WHEN $7::text IS NULL THEN NULL ELSE $8 END)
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
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>One message, or null when it is gone.</summary>
    public static async Task<PendingMessage?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, endpoint_id, event_type, body, status FROM webhooks.messages WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new PendingMessage(WebhookMessageId.From(reader.GetGuid(0)), WebhookId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4))
            : null;
    }

    /// <summary>Gives a <c>pending</c> message its final state; false when it was not pending any more.</summary>
    public static async Task<bool> FinishAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId id, string status, int? responseStatus, string? error,
        int? durationMs, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE webhooks.messages SET status = $3, response_status = $4, error = $5, duration_ms = $6, completed_at = $7
            WHERE project_id = $1 AND id = $2 AND status = 'pending'
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Text(status));
        command.Parameters.Add(WebhooksSql.Integer(responseStatus));
        command.Parameters.Add(WebhooksSql.Text(error));
        command.Parameters.Add(WebhooksSql.Integer(durationMs));
        command.Parameters.Add(WebhooksSql.Time(completedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> messages made before <paramref name="cutOff"/>.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset cutOff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            DELETE FROM webhooks.messages WHERE id IN (
                SELECT id FROM webhooks.messages WHERE project_id = $1 AND created_at < $2 LIMIT $3)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Time(cutOff));
        command.Parameters.Add(WebhooksSql.Integer(TrimBatchSize));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks every message still <c>pending</c> since before <paramref name="staleBefore"/> <c>failed</c> with <c>internal</c> (AC-21).</summary>
    public static async Task<int> SweepStaleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset staleBefore, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE webhooks.messages SET status = 'failed', error = 'internal', completed_at = $3
            WHERE project_id = $1 AND status = 'pending' AND created_at < $2
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Time(staleBefore));
        command.Parameters.Add(WebhooksSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
