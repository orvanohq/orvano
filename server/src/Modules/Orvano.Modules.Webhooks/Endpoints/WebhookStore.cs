using Npgsql;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>A row of <c>webhooks.endpoints</c>.</summary>
internal sealed record StoredWebhook(
    WebhookId Id,
    ProjectId ProjectId,
    string Url,
    IReadOnlyList<string> Events,
    string? Description,
    bool Enabled,
    byte[] Secret,
    byte[]? PreviousSecret,
    DateTimeOffset? PreviousSecretExpiresAt,
    DateTimeOffset? SecretRotatedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? DisabledReason = null,
    DateTimeOffset? DisabledAt = null,
    DateTimeOffset? DisabledNotifiedAt = null,
    DateTimeOffset? FailingSince = null,
    DateTimeOffset? HealthResetAt = null)
{
    /// <summary>The fields an audit diff names (never a secret); the URL with its query redacted.</summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("url", WebhookUrl.Redacted(Url)), ("events", Events), ("description", Description), ("enabled", Enabled)];

    /// <summary>The old secret's end when it still signs at <paramref name="now"/>, else null (AC-4).</summary>
    public DateTimeOffset? LivePreviousUntil(DateTimeOffset now) =>
        PreviousSecret is not null && PreviousSecretExpiresAt is { } until && until > now ? until : null;
}

/// <summary>The newest message of an endpoint, tests included, for <c>last_delivery</c>.</summary>
internal sealed record StoredDelivery(
    WebhookMessageId Id, string EventType, string Status, int? ResponseStatus, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt,
    int AttemptCount, DateTimeOffset? NextAttemptAt);

/// <summary>Reads and writes <c>webhooks.endpoints</c> in the caller's transaction, behind the project wall.</summary>
internal static class WebhookStore
{
    private const string Columns = "e.id, e.project_id, e.url, e.events, e.description, e.enabled, e.secret, e.previous_secret, e.previous_secret_expires_at, e.secret_rotated_at, e.created_at, e.updated_at, "
        + "e.disabled_reason, e.disabled_at, e.disabled_notified_at, e.failing_since, e.health_reset_at";

    private const string DeliveryColumns = "d.id, d.event_type, d.status, d.response_status, d.error, d.created_at, d.completed_at, d.attempt_count, d.next_attempt_at";

    /// <summary>The column index of the first <c>last_delivery</c> column.</summary>
    private const int DeliveryAt = 17;

    private const string LastDelivery = """
        LEFT JOIN LATERAL (
            SELECT m.id, m.event_type, m.status, m.response_status, m.error, m.created_at, m.completed_at, m.attempt_count, m.next_attempt_at
            FROM webhooks.messages m WHERE m.endpoint_id = e.id ORDER BY m.created_at DESC, m.id DESC LIMIT 1
        ) d ON true
        """;

    public static async Task<int> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM webhooks.endpoints WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StoredWebhook webhook, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO webhooks.endpoints (id, project_id, url, events, description, enabled, secret, previous_secret, previous_secret_expires_at, secret_rotated_at, created_at, updated_at, health_reset_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, NULL, NULL, NULL, $8, $8, $8)
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(webhook.Id.Value));
        command.Parameters.Add(WebhooksSql.Uuid(webhook.ProjectId.Value));
        command.Parameters.Add(WebhooksSql.Text(webhook.Url));
        command.Parameters.Add(WebhooksSql.TextArray(webhook.Events));
        command.Parameters.Add(WebhooksSql.Text(webhook.Description));
        command.Parameters.Add(WebhooksSql.Boolean(webhook.Enabled));
        command.Parameters.Add(WebhooksSql.Bytes(webhook.Secret));
        command.Parameters.Add(WebhooksSql.Time(webhook.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page, newest first, each with its newest message.</summary>
    public static async Task<IReadOnlyList<(StoredWebhook Webhook, StoredDelivery? Last)>> ListAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, (DateTimeOffset At, Guid Id)? before, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns}, {DeliveryColumns}
            FROM webhooks.endpoints e
            {LastDelivery}
            WHERE e.project_id = $1 AND ($2::timestamptz IS NULL OR (e.created_at, e.id) < ($2, $3))
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.NullableTime(before?.At));
        command.Parameters.Add(WebhooksSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(WebhooksSql.Integer(limit));
        var rows = new List<(StoredWebhook, StoredDelivery?)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((Read(reader), ReadDelivery(reader, DeliveryAt)));
        }

        return rows;
    }

    /// <summary>One endpoint and its newest message, or null; <paramref name="forUpdate"/> locks the endpoint row.</summary>
    public static async Task<(StoredWebhook Webhook, StoredDelivery? Last)?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns}, {DeliveryColumns}
            FROM webhooks.endpoints e
            {LastDelivery}
            WHERE e.project_id = $1 AND e.id = $2
            {(forUpdate ? "FOR UPDATE OF e" : "")}
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (Read(reader), ReadDelivery(reader, DeliveryAt)) : null;
    }

    /// <summary>Writes the fields a change may touch: never the lease, which only the lane writes.</summary>
    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StoredWebhook webhook, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE webhooks.endpoints
            SET url = $3, events = $4, description = $5, enabled = $6, secret = $7, previous_secret = $8,
                previous_secret_expires_at = $9, secret_rotated_at = $10, updated_at = $11, disabled_reason = $12, disabled_at = $13,
                disabled_notified_at = $14, failing_since = $15, health_reset_at = $16
            WHERE project_id = $1 AND id = $2
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(webhook.ProjectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(webhook.Id.Value));
        command.Parameters.Add(WebhooksSql.Text(webhook.Url));
        command.Parameters.Add(WebhooksSql.TextArray(webhook.Events));
        command.Parameters.Add(WebhooksSql.Text(webhook.Description));
        command.Parameters.Add(WebhooksSql.Boolean(webhook.Enabled));
        command.Parameters.Add(WebhooksSql.Bytes(webhook.Secret));
        command.Parameters.Add(WebhooksSql.Bytes(webhook.PreviousSecret));
        command.Parameters.Add(WebhooksSql.NullableTime(webhook.PreviousSecretExpiresAt));
        command.Parameters.Add(WebhooksSql.NullableTime(webhook.SecretRotatedAt));
        command.Parameters.Add(WebhooksSql.Time(webhook.UpdatedAt));
        command.Parameters.Add(WebhooksSql.Text(webhook.DisabledReason));
        command.Parameters.Add(WebhooksSql.NullableTime(webhook.DisabledAt));
        command.Parameters.Add(WebhooksSql.NullableTime(webhook.DisabledNotifiedAt));
        command.Parameters.Add(WebhooksSql.NullableTime(webhook.FailingSince));
        command.Parameters.Add(WebhooksSql.Time(webhook.HealthResetAt ?? webhook.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an endpoint; its messages go with it (the foreign key cascades).</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM webhooks.endpoints WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every enabled endpoint of the project, with its open message count, for the consumer.</summary>
    public static async Task<IReadOnlyList<(StoredWebhook Webhook, int Pending)>> ListEnabledAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns},
                (SELECT count(*)::int FROM webhooks.messages m WHERE m.endpoint_id = e.id AND m.status IN ('pending', 'retrying'))
            FROM webhooks.endpoints e
            WHERE e.project_id = $1 AND e.enabled
            ORDER BY e.created_at, e.id
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        var rows = new List<(StoredWebhook, int)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((Read(reader), reader.GetInt32(DeliveryAt)));
        }

        return rows;
    }

    /// <summary>Deletes every endpoint of a deleted project, and with them its messages.</summary>
    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM webhooks.endpoints WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static StoredWebhook Read(NpgsqlDataReader reader) => new(
        WebhookId.From(reader.GetGuid(0)),
        ProjectId.From(reader.GetGuid(1)),
        reader.GetString(2),
        reader.GetFieldValue<string[]>(3),
        WebhooksSql.NullableString(reader, 4),
        reader.GetBoolean(5),
        reader.GetFieldValue<byte[]>(6),
        WebhooksSql.NullableBytes(reader, 7),
        WebhooksSql.NullableTime(reader, 8),
        WebhooksSql.NullableTime(reader, 9),
        WebhooksSql.Timestamp(reader, 10),
        WebhooksSql.Timestamp(reader, 11),
        WebhooksSql.NullableString(reader, 12),
        WebhooksSql.NullableTime(reader, 13),
        WebhooksSql.NullableTime(reader, 14),
        WebhooksSql.NullableTime(reader, 15),
        WebhooksSql.Timestamp(reader, 16));

    private static StoredDelivery? ReadDelivery(NpgsqlDataReader reader, int at) => reader.IsDBNull(at)
        ? null
        : new StoredDelivery(
            WebhookMessageId.From(reader.GetGuid(at)),
            reader.GetString(at + 1),
            reader.GetString(at + 2),
            WebhooksSql.NullableInt(reader, at + 3),
            WebhooksSql.NullableString(reader, at + 4),
            WebhooksSql.Timestamp(reader, at + 5),
            WebhooksSql.NullableTime(reader, at + 6),
            reader.GetInt32(at + 7),
            WebhooksSql.NullableTime(reader, at + 8));
}
