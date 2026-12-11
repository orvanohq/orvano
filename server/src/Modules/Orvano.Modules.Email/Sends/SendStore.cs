using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Topics;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Sends;

/// <summary>One send (spec 0054, "Data model": <c>email.sends</c>).</summary>
internal sealed record SendRecord(
    EmailSendId Id,
    EmailTopicId? TopicId,
    string? TopicKey,
    Guid[]? UserIds,
    string Subject,
    string Text,
    string? Html,
    string? ReplyTo,
    int Estimated,
    bool Expanded,
    Guid? ExpandedThrough,
    int Skipped,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public bool IsTopicSend => TopicKey is not null;
}

/// <summary>
/// Plain Npgsql commands on <c>email.sends</c>. Every caller has set the project's wall in its transaction first.
/// </summary>
internal static class SendStore
{
    private const string Columns =
        "id, topic_id, topic_key, user_ids, subject, text, html, reply_to, estimated, expanded, expanded_through, skipped, error, created_at, updated_at";

    public static string LockName(ProjectId project) => $"orvano.email.sends:{project}";

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, SendRecord send, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO email.sends (project_id, {Columns})
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, NULL, 0, NULL, $12, $12)
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Uuid(send.Id.Value));
        command.Parameters.Add(EmailSql.NullableUuid(send.TopicId?.Value));
        command.Parameters.Add(EmailSql.Text(send.TopicKey));
        command.Parameters.Add(send.UserIds is null
            ? new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid }
            : SubscriptionStore.UuidArray(send.UserIds));
        command.Parameters.Add(EmailSql.Text(send.Subject));
        command.Parameters.Add(EmailSql.Text(send.Text));
        command.Parameters.Add(EmailSql.Text(send.Html));
        command.Parameters.Add(EmailSql.Text(send.ReplyTo));
        command.Parameters.Add(EmailSql.Integer(send.Estimated));
        command.Parameters.Add(new NpgsqlParameter { Value = send.Expanded, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean });
        command.Parameters.Add(EmailSql.Time(send.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The send, or <see langword="null"/>. <paramref name="lockClause"/> is empty or <c>FOR UPDATE</c>.</summary>
    public static async Task<SendRecord?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId id, string lockClause,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.sends WHERE id = $1 {lockClause}", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>One page of the project's sends, newest first.</summary>
    public static async Task<List<SendRecord>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project,
        (DateTimeOffset CreatedAt, Guid Id)? before, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM email.sends
             WHERE project_id = $1 AND ($2::timestamptz IS NULL OR (created_at, id) < ($2, $3))
             ORDER BY created_at DESC, id DESC LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.NullableTime(before?.CreatedAt));
        command.Parameters.Add(EmailSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(EmailSql.Integer(limit));
        var sends = new List<SendRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sends.Add(Read(reader));
        }

        return sends;
    }

    /// <summary>The project's sends made after <paramref name="since"/>, oldest first, as (time, estimate): the daily limit's window (AC-12).</summary>
    public static async Task<List<(DateTimeOffset CreatedAt, int Estimated)>> WindowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project,
        DateTimeOffset since, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT created_at, estimated FROM email.sends WHERE project_id = $1 AND created_at > $2 ORDER BY created_at, id", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Time(since));
        var window = new List<(DateTimeOffset, int)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            window.Add((EmailSql.Timestamp(reader, 0), reader.GetInt32(1)));
        }

        return window;
    }

    /// <summary>
    /// Up to <paramref name="limit"/> IDs of a user send's list after <paramref name="after"/> (and through
    /// <paramref name="through"/> when given), in the database's uuid order, the same order the topic batches use.
    /// </summary>
    public static async Task<List<Guid>> UserBatchAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, EmailSendId send, Guid? after, Guid? through, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT u FROM email.sends s, unnest(s.user_ids) u
             WHERE s.id = $1 AND ($2::uuid IS NULL OR u > $2) AND ($3::uuid IS NULL OR u <= $3)
             ORDER BY u LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(send.Value));
        command.Parameters.Add(EmailSql.NullableUuid(after));
        command.Parameters.Add(EmailSql.NullableUuid(through));
        command.Parameters.Add(EmailSql.Integer(limit));
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Records one batch of the fan out: how far it got and how many it skipped.</summary>
    public static async Task AdvanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId send, Guid through, int skipped, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.sends SET expanded_through = $2, skipped = skipped + $3, updated_at = $4 WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(send.Value));
        command.Parameters.Add(EmailSql.Uuid(through));
        command.Parameters.Add(EmailSql.Integer(skipped));
        command.Parameters.Add(EmailSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends the fan out, with the reason when it stopped early.</summary>
    public static async Task FinishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId send, string? error, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.sends SET expanded = true, error = $2, updated_at = $3 WHERE id = $1 AND NOT expanded", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(send.Value));
        command.Parameters.Add(EmailSql.Text(error));
        command.Parameters.Add(EmailSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every send of the project (their messages go with them).</summary>
    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.sends WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes up to <paramref name="limit"/> of the project's sends made before <paramref name="cutOff"/>, with their messages.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DateTimeOffset cutOff, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM email.sends WHERE id IN (SELECT id FROM email.sends WHERE project_id = $1 AND created_at < $2 LIMIT $3)", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Time(cutOff));
        command.Parameters.Add(EmailSql.Integer(limit));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SendRecord Read(NpgsqlDataReader reader) => new(
        EmailSendId.From(reader.GetGuid(0)),
        reader.IsDBNull(1) ? null : EmailTopicId.From(reader.GetGuid(1)),
        EmailSql.NullableString(reader, 2),
        reader.IsDBNull(3) ? null : reader.GetFieldValue<Guid[]>(3),
        reader.GetString(4),
        reader.GetString(5),
        EmailSql.NullableString(reader, 6),
        EmailSql.NullableString(reader, 7),
        reader.GetInt32(8),
        reader.GetBoolean(9),
        reader.IsDBNull(10) ? null : reader.GetGuid(10),
        reader.GetInt32(11),
        EmailSql.NullableString(reader, 12),
        EmailSql.Timestamp(reader, 13),
        EmailSql.Timestamp(reader, 14));
}
