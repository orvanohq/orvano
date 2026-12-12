using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>One header as the log keeps it: the name lower case, the value as sent or received, or <c>[redacted]</c>.</summary>
/// <param name="Name">The header's name, lower case.</param>
/// <param name="Value">Its value.</param>
internal sealed record HeaderEntry(string Name, string Value);

/// <summary>One try of one message (spec 0058, AC-6), as <c>webhooks.attempts</c> holds it.</summary>
internal sealed record AttemptRecord(
    int Number,
    string Trigger,
    DateTimeOffset StartedAt,
    int? DurationMs,
    string Status,
    int? ResponseStatus,
    string? Error,
    string RequestUrl,
    IReadOnlyList<HeaderEntry> RequestHeaders,
    IReadOnlyList<HeaderEntry>? ResponseHeaders,
    string? ResponseBody,
    bool ResponseTruncated,
    bool ResponseWithheld);

/// <summary>
/// Reads and writes <c>webhooks.attempts</c> in the caller's transaction, behind the project wall. Part of the named
/// exception to the outbox rule (spec 0058, AC-22); rows leave with their message (the foreign key cascades).
/// </summary>
internal static class AttemptStore
{
    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId messageId, AttemptRecord attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        await using var command = new NpgsqlCommand("""
            INSERT INTO webhooks.attempts (message_id, project_id, number, trigger, started_at, duration_ms, status, response_status, error, request_url,
                request_headers, response_headers, response_body, response_truncated, response_withheld)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(messageId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Integer(attempt.Number));
        command.Parameters.Add(WebhooksSql.Text(attempt.Trigger));
        command.Parameters.Add(WebhooksSql.Time(attempt.StartedAt));
        command.Parameters.Add(WebhooksSql.Integer(attempt.DurationMs));
        command.Parameters.Add(WebhooksSql.Text(attempt.Status));
        command.Parameters.Add(WebhooksSql.Integer(attempt.ResponseStatus));
        command.Parameters.Add(WebhooksSql.Text(attempt.Error));
        command.Parameters.Add(WebhooksSql.Text(attempt.RequestUrl));
        command.Parameters.Add(Json(attempt.RequestHeaders));
        command.Parameters.Add(Json(attempt.ResponseHeaders));
        command.Parameters.Add(WebhooksSql.Text(attempt.ResponseBody));
        command.Parameters.Add(WebhooksSql.Boolean(attempt.ResponseTruncated));
        command.Parameters.Add(WebhooksSql.Boolean(attempt.ResponseWithheld));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every try of one message, oldest first.</summary>
    public static async Task<IReadOnlyList<AttemptRecord>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT number, trigger, started_at, duration_ms, status, response_status, error, request_url, request_headers::text, response_headers::text,
                response_body, response_truncated, response_withheld
            FROM webhooks.attempts WHERE project_id = $1 AND message_id = $2
            ORDER BY number
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(messageId.Value));
        var rows = new List<AttemptRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new AttemptRecord(
                reader.GetInt32(0),
                reader.GetString(1),
                WebhooksSql.Timestamp(reader, 2),
                WebhooksSql.NullableInt(reader, 3),
                reader.GetString(4),
                WebhooksSql.NullableInt(reader, 5),
                WebhooksSql.NullableString(reader, 6),
                reader.GetString(7),
                Headers(reader.GetString(8)) ?? [],
                WebhooksSql.NullableString(reader, 9) is { } response ? Headers(response) : null,
                WebhooksSql.NullableString(reader, 10),
                reader.GetBoolean(11),
                reader.GetBoolean(12)));
        }

        return rows;
    }

    private static NpgsqlParameter Json(IReadOnlyList<HeaderEntry>? headers) => new()
    {
        Value = headers is null ? DBNull.Value : JsonSerializer.Serialize([.. headers], WebhooksJsonContext.Default.ListHeaderEntry),
        NpgsqlDbType = NpgsqlDbType.Jsonb,
    };

    private static List<HeaderEntry>? Headers(string json) => JsonSerializer.Deserialize(json, WebhooksJsonContext.Default.ListHeaderEntry);
}
