using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Topics;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// One send (spec 0054, "Data model": <c>email.sends</c>, with spec 0056's columns) without its content: what the lists,
/// the fan out and the cancel read. The text, HTML and variables are read only by <see cref="SendStore.ContentAsync"/>.
/// </summary>
internal sealed record SendRecord(
    EmailSendId Id,
    EmailTopicId? TopicId,
    string? TopicKey,
    Guid[]? UserIds,
    string Subject,
    string? TemplateKey,
    string? ReplyTo,
    int Estimated,
    bool Expanded,
    Guid? ExpandedThrough,
    int Skipped,
    string? Error,
    DateTimeOffset SendAt,
    DateTimeOffset? DispatchedAt,
    DateTimeOffset? CanceledAt,
    string CreatedByType,
    Guid CreatedById,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public bool IsTopicSend => TopicKey is not null;

    /// <summary>
    /// The status (spec 0056, "Value sourcing"): <c>canceled</c>; <c>scheduled</c> before dispatch while
    /// <c>send_at</c> is ahead; then spec 0054's <c>queued</c>, <c>sending</c> and <c>done</c>.
    /// </summary>
    public string StatusAt(DateTimeOffset now, int queuedMessages) =>
        CanceledAt is not null ? "canceled"
        : DispatchedAt is null && SendAt > now ? "scheduled"
        : !Expanded ? "queued"
        : queuedMessages > 0 ? "sending"
        : "done";
}

/// <summary>A send's content and variable values, read only to dispatch or render it.</summary>
internal sealed record SendContentRecord(string Subject, string Text, string? Html, IReadOnlyDictionary<string, string> Variables);

/// <summary>A new send's row.</summary>
internal sealed record NewSend(SendRecord Send, string Text, string? Html, string? VariablesJson);

/// <summary>
/// Plain Npgsql commands on <c>email.sends</c>. Every caller has set the project's wall in its transaction first.
/// </summary>
internal static class SendStore
{
    private const string Columns =
        "id, topic_id, topic_key, user_ids, subject, template_key, reply_to, estimated, expanded, expanded_through, skipped, error, "
        + "send_at, dispatched_at, canceled_at, created_by_type, created_by_id, created_at, updated_at";

    public static string LockName(ProjectId project) => $"orvano.email.sends:{project}";

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, NewSend row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        var send = row.Send;
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO email.sends (project_id, id, topic_id, topic_key, user_ids, subject, text, html, reply_to, estimated, expanded, expanded_through,
                                     skipped, error, template_key, variables, send_at, created_by_type, created_by_id, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, false, NULL, 0, NULL, $11, $12::jsonb, $13, $14, $15, $16, $16)
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Uuid(send.Id.Value));
        command.Parameters.Add(EmailSql.NullableUuid(send.TopicId?.Value));
        command.Parameters.Add(EmailSql.Text(send.TopicKey));
        command.Parameters.Add(send.UserIds is null
            ? new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid }
            : SubscriptionStore.UuidArray(send.UserIds));
        command.Parameters.Add(EmailSql.Text(send.Subject));
        command.Parameters.Add(EmailSql.Text(row.Text));
        command.Parameters.Add(EmailSql.Text(row.Html));
        command.Parameters.Add(EmailSql.Text(send.ReplyTo));
        command.Parameters.Add(EmailSql.Integer(send.Estimated));
        command.Parameters.Add(EmailSql.Text(send.TemplateKey));
        command.Parameters.Add(EmailSql.Text(row.VariablesJson));
        command.Parameters.Add(EmailSql.Time(send.SendAt));
        command.Parameters.Add(EmailSql.Text(send.CreatedByType));
        command.Parameters.Add(EmailSql.Uuid(send.CreatedById));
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

    /// <summary>The send's content and values, or <see langword="null"/> when it is gone.</summary>
    public static async Task<SendContentRecord?> ContentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT subject, text, html, variables::text FROM email.sends WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new SendContentRecord(reader.GetString(0), reader.GetString(1), EmailSql.NullableString(reader, 2),
                SendVariables.FromJson(EmailSql.NullableString(reader, 3)))
            : null;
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

    /// <summary>
    /// The daily limit's window around <paramref name="sendAt"/> (spec 0056, AC-10): the time and estimate of every
    /// send of the project that is not canceled with <c>send_at</c> within 24 hours either side, oldest first.
    /// <paramref name="except"/> leaves one send out (the dispatch's own).
    /// </summary>
    public static async Task<List<(DateTimeOffset SendAt, int Estimated)>> WindowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project,
        DateTimeOffset sendAt, EmailSendId? except, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT send_at, estimated FROM email.sends
             WHERE project_id = $1 AND canceled_at IS NULL AND send_at > $2 AND send_at < $3 AND id <> $4
             ORDER BY send_at, id
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Time(sendAt - DailyLimit.Window));
        command.Parameters.Add(EmailSql.Time(sendAt + DailyLimit.Window));
        command.Parameters.Add(EmailSql.Uuid(except?.Value ?? Guid.Empty));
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

    /// <summary>Records the dispatch (spec 0056, AC-11): its time and the counted estimate. No event (a named exception).</summary>
    public static async Task DispatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId send, int estimated, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.sends SET dispatched_at = $2, estimated = $3, updated_at = $2 WHERE id = $1 AND dispatched_at IS NULL AND canceled_at IS NULL",
            connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(send.Value));
        command.Parameters.Add(EmailSql.Time(now));
        command.Parameters.Add(EmailSql.Integer(estimated));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels a send that has not been dispatched (spec 0056, AC-11 and AC-13); <see langword="false"/> when it could not.</summary>
    public static async Task<bool> CancelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailSendId send, string error, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE email.sends SET canceled_at = $2, error = $3, updated_at = $2
             WHERE id = $1 AND canceled_at IS NULL AND dispatched_at IS NULL AND NOT expanded
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(send.Value));
        command.Parameters.Add(EmailSql.Time(now));
        command.Parameters.Add(EmailSql.Text(error));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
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

    /// <summary>Deletes up to <paramref name="limit"/> of the project's sends whose <c>send_at</c> is before <paramref name="cutOff"/>, with their messages (spec 0056, AC-18).</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DateTimeOffset cutOff, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM email.sends WHERE id IN (SELECT id FROM email.sends WHERE project_id = $1 AND send_at < $2 LIMIT $3)", connection, transaction);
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
        EmailSql.NullableString(reader, 5),
        EmailSql.NullableString(reader, 6),
        reader.GetInt32(7),
        reader.GetBoolean(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.GetInt32(10),
        EmailSql.NullableString(reader, 11),
        EmailSql.Timestamp(reader, 12),
        reader.IsDBNull(13) ? null : EmailSql.Timestamp(reader, 13),
        reader.IsDBNull(14) ? null : EmailSql.Timestamp(reader, 14),
        reader.GetString(15),
        reader.GetGuid(16),
        EmailSql.Timestamp(reader, 17),
        EmailSql.Timestamp(reader, 18));
}
