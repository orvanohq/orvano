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

    public static readonly IReadOnlyList<string> All = [Queued, Sent, Failed];
}

/// <summary>One email row as the send job reads it under its row lock.</summary>
internal sealed record LockedEmail(string Status, int Attempts, string? Error);

/// <summary>One email row as the list shows it.</summary>
internal sealed record EmailMessageRow(
    EmailId Id,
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
        SELECT id, kind, to_address, user_id, status, attempts, error, created_at, updated_at, sent_at
          FROM email.messages
         WHERE project_id = $1
           AND ($2::text IS NULL OR status = $2)
           AND ($3::text IS NULL OR kind = $3)
           AND ($4::timestamptz IS NULL OR (created_at, id) < ($4, $5))
         ORDER BY created_at DESC, id DESC
         LIMIT $6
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
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Select, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(status));
        command.Parameters.Add(EmailSql.Text(kind));
        command.Parameters.Add(EmailSql.NullableTime(before?.CreatedAt));
        command.Parameters.Add(EmailSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(EmailSql.Integer(limit));
        var rows = new List<EmailMessageRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new EmailMessageRow(
                EmailId.From(reader.GetGuid(0)),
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
