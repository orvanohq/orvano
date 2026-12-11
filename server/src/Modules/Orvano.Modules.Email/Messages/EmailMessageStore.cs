using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Messages;

/// <summary>The status words of an email row (spec 0017, "Data model").</summary>
internal static class EmailStatus
{
    public const string Queued = "queued";
    public const string Sent = "sent";
    public const string Failed = "failed";

    /// <summary>A send message that was never handed to SMTP (spec 0054, AC-16). Final.</summary>
    public const string Skipped = "skipped";

    public static readonly IReadOnlyList<string> All = [Queued, Sent, Failed, Skipped];
}

/// <summary>One email row as the send job reads it under its row lock.</summary>
internal sealed record LockedEmail(string Status, int Attempts, string? Error);

/// <summary>One send message as its job reads it under the row lock (spec 0054).</summary>
internal sealed record LockedSendMessage(string Status, int Attempts, string? Error, string To, UserId UserId, EmailTopicId? TopicId);

/// <summary>A send's messages counted by status.</summary>
internal sealed record SendCounts(int Queued, int Sent, int Failed, int Skipped)
{
    public static readonly SendCounts None = new(0, 0, 0, 0);
}

/// <summary>One email row as the list shows it.</summary>
internal sealed record EmailMessageRow(
    EmailId Id,
    EmailSendId? SendId,
    string Kind,
    string To,
    UserId? UserId,
    string Status,
    int Attempts,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt);

/// <summary>
/// Plain Npgsql commands on <c>email.messages</c>. Every caller has set the project's wall in its transaction first
/// (<see cref="EmailSql.UseProjectAsync"/>), so a command sees and writes that project's rows only.
/// </summary>
internal static class EmailMessageStore
{
    public const int TrimBatchSize = 1000;

    private const string Insert = """
        INSERT INTO email.messages (id, project_id, kind, to_address, user_id, status, attempts, created_at, updated_at)
        VALUES ($1, $2, $3, $4, $5, 'queued', 0, $6, $6)
        ON CONFLICT (id) DO NOTHING
        """;

    private const string Lock = "SELECT status, attempts, error FROM email.messages WHERE id = $1 FOR UPDATE";

    private const string Update = """
        UPDATE email.messages SET status = $2, attempts = $3, error = $4, updated_at = $5, sent_at = $6 WHERE id = $1
        """;

    private const string Select = """
        SELECT id, kind, to_address, user_id, status, attempts, error, created_at, updated_at, sent_at, send_id
          FROM email.messages
         WHERE project_id = $1
           AND ($2::text IS NULL OR status = $2)
           AND ($3::text IS NULL OR kind = $3)
           AND ($4::timestamptz IS NULL OR (created_at, id) < ($4, $5))
           AND ($7::uuid IS NULL OR send_id = $7)
           AND ($8::text IS NULL OR ($8 = 'send') = (kind = 'send'))
           AND ($9::uuid IS NULL OR user_id = $9)
         ORDER BY created_at DESC, id DESC
         LIMIT $6
        """;

    private const string InsertSend = """
        INSERT INTO email.messages (id, project_id, kind, to_address, user_id, status, attempts, created_at, updated_at, send_id, topic_id)
        VALUES ($1, $2, 'send', $3, $4, 'queued', 0, $5, $5, $6, $7)
        ON CONFLICT (send_id, user_id) WHERE send_id IS NOT NULL DO NOTHING
        """;

    private const string LockSend = """
        SELECT status, attempts, error, to_address, user_id, topic_id FROM email.messages WHERE id = $1 AND kind = 'send' FOR UPDATE
        """;

    private const string CountSends = """
        SELECT send_id, status, count(*) FROM email.messages WHERE send_id = ANY($1) GROUP BY send_id, status
        """;

    private const string DeleteProject = "DELETE FROM email.messages WHERE project_id = $1";

    private const string DeleteUser = """
        DELETE FROM email.messages
        WHERE project_id = $1 AND (user_id = $2 OR ($3::text IS NOT NULL AND lower(to_address) = lower($3::text)))
        """;

    private const string Trim = """
        DELETE FROM email.messages WHERE id IN (
          SELECT id FROM email.messages WHERE project_id = $1 AND created_at < $2 LIMIT $3)
        """;

    /// <summary>Adds the row as <c>queued</c> unless it is already there (a repeated run of the same job).</summary>
    public static async Task InsertQueuedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EmailId id,
        ProjectId projectId,
        string kind,
        string to,
        UserId? userId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Insert, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(kind));
        command.Parameters.Add(EmailSql.Text(to));
        command.Parameters.Add(EmailSql.NullableUuid(userId?.Value));
        command.Parameters.Add(EmailSql.Time(requestedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the row <c>FOR UPDATE</c>, or <see langword="null"/> when it is gone (its project was forgotten).</summary>
    public static async Task<LockedEmail?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Lock, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new LockedEmail(reader.GetString(0), reader.GetInt32(1), EmailSql.NullableString(reader, 2))
            : null;
    }

    /// <summary>Writes the outcome of an attempt; <c>sent_at</c> is set to <paramref name="now"/> exactly when the status is <c>sent</c>.</summary>
    public static async Task UpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EmailId id,
        string status,
        int attempts,
        string? error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Update, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        command.Parameters.Add(EmailSql.Text(status));
        command.Parameters.Add(EmailSql.Integer(attempts));
        command.Parameters.Add(EmailSql.Text(error));
        command.Parameters.Add(EmailSql.Time(now));
        command.Parameters.Add(EmailSql.NullableTime(status == EmailStatus.Sent ? now : null));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page of the project's rows, newest first; <paramref name="limit"/> rows at most.</summary>
    public static async Task<List<EmailMessageRow>> ListAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ProjectId projectId,
        string? status,
        string? kind,
        (DateTimeOffset CreatedAt, Guid Id)? before,
        int limit,
        CancellationToken cancellationToken,
        EmailSendId? sendId = null,
        string? source = null,
        UserId? userId = null)
    {
        await using var command = new NpgsqlCommand(Select, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(status));
        command.Parameters.Add(EmailSql.Text(kind));
        command.Parameters.Add(EmailSql.NullableTime(before?.CreatedAt));
        command.Parameters.Add(EmailSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(EmailSql.Integer(limit));
        command.Parameters.Add(EmailSql.NullableUuid(sendId?.Value));
        command.Parameters.Add(EmailSql.Text(source));
        command.Parameters.Add(EmailSql.NullableUuid(userId?.Value));
        var rows = new List<EmailMessageRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new EmailMessageRow(
                EmailId.From(reader.GetGuid(0)),
                reader.IsDBNull(10) ? null : EmailSendId.From(reader.GetGuid(10)),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : UserId.From(reader.GetGuid(3)),
                reader.GetString(4),
                reader.GetInt32(5),
                EmailSql.NullableString(reader, 6),
                EmailSql.Timestamp(reader, 7),
                EmailSql.Timestamp(reader, 8),
                reader.IsDBNull(9) ? null : EmailSql.Timestamp(reader, 9)));
        }

        return rows;
    }

    /// <summary>Adds one send message as <c>queued</c>; <see langword="false"/> when the send already has one for this user.</summary>
    public static async Task<bool> InsertSendMessageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EmailId id,
        ProjectId projectId,
        EmailSendId sendId,
        EmailTopicId? topicId,
        UserId userId,
        string to,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(InsertSend, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(to));
        command.Parameters.Add(EmailSql.Uuid(userId.Value));
        command.Parameters.Add(EmailSql.Time(now));
        command.Parameters.Add(EmailSql.Uuid(sendId.Value));
        command.Parameters.Add(EmailSql.NullableUuid(topicId?.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Reads a send message <c>FOR UPDATE</c>, or <see langword="null"/> when it is gone.</summary>
    public static async Task<LockedSendMessage?> LockSendMessageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockSend, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new LockedSendMessage(reader.GetString(0), reader.GetInt32(1), EmailSql.NullableString(reader, 2), reader.GetString(3),
                UserId.From(reader.GetGuid(4)), reader.IsDBNull(5) ? null : EmailTopicId.From(reader.GetGuid(5)))
            : null;
    }

    /// <summary>The message counts of each send in <paramref name="sendIds"/>, in one grouped query.</summary>
    public static async Task<Dictionary<Guid, SendCounts>> CountSendsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<Guid> sendIds,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, SendCounts>();
        if (sendIds.Count == 0)
        {
            return counts;
        }

        await using var command = new NpgsqlCommand(CountSends, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = sendIds.ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var n = (int)reader.GetInt64(2);
            var c = counts.GetValueOrDefault(id) ?? SendCounts.None;
            counts[id] = reader.GetString(1) switch
            {
                EmailStatus.Queued => c with { Queued = n },
                EmailStatus.Sent => c with { Sent = n },
                EmailStatus.Failed => c with { Failed = n },
                _ => c with { Skipped = n },
            };
        }

        return counts;
    }

    /// <summary>Deletes every row of the project; answers how many went.</summary>
    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteProject, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a deleted user's rows (spec 0027, AC-8): those naming the user, and those sent to the address, compared
    /// ignoring case. The caller has set the project wall.
    /// </summary>
    public static async Task<int> DeleteUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, UserId userId, string? email,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteUser, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Uuid(userId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)email ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> of the project's rows made before <paramref name="cutOff"/>.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset cutOff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Trim, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Time(cutOff));
        command.Parameters.Add(EmailSql.Integer(TrimBatchSize));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
