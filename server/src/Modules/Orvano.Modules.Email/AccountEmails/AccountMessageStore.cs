using Npgsql;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AccountEmails;

/// <summary>The wire names of the account email kinds, as <c>email.account_messages.kind</c> stores them.</summary>
internal static class AccountEmailKinds
{
    public const string Invitation = "invitation";
    public const string PasswordReset = "password_reset";
    public const string WebhookDisabled = "webhook_disabled";

    public static readonly IReadOnlyList<string> All = [Invitation, PasswordReset, WebhookDisabled];

    public static string ToName(this Contracts.AccountEmailKind kind) => kind switch
    {
        Contracts.AccountEmailKind.Invitation => Invitation,
        Contracts.AccountEmailKind.PasswordReset => PasswordReset,
        Contracts.AccountEmailKind.WebhookDisabled => WebhookDisabled,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an account email kind."),
    };

    public static bool TryParse(string? name, out Contracts.AccountEmailKind kind)
    {
        switch (name)
        {
            case Invitation:
                kind = Contracts.AccountEmailKind.Invitation;
                return true;
            case PasswordReset:
                kind = Contracts.AccountEmailKind.PasswordReset;
                return true;
            case WebhookDisabled:
                kind = Contracts.AccountEmailKind.WebhookDisabled;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>The <c>kind</c> tag of <c>orvano.email.sends</c> (spec 0024, AC-20), kept apart from the auth email kinds.</summary>
    public static string MetricKind(string name) => name == PasswordReset ? "account_password_reset" : name;
}

/// <summary>One account email row as the list shows it.</summary>
internal sealed record AccountMessageRow(
    EmailId Id,
    string Kind,
    string To,
    AccountId? AccountId,
    InvitationId? InvitationId,
    string Status,
    int Attempts,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt);

/// <summary>
/// Plain Npgsql commands on <c>email.account_messages</c> (spec 0024): instance data, no project and no wall. Written
/// only by the send job, never in a caller's transaction.
/// </summary>
internal static class AccountMessageStore
{
    public const int TrimBatchSize = 1000;

    private const string Insert = """
        INSERT INTO email.account_messages (id, kind, to_address, account_id, invitation_id, status, attempts, created_at, updated_at)
        VALUES ($1, $2, $3, $4, $5, 'queued', 0, $6, $6)
        ON CONFLICT (id) DO NOTHING
        """;

    private const string Lock = "SELECT status, attempts, error FROM email.account_messages WHERE id = $1 FOR UPDATE";

    private const string Update = """
        UPDATE email.account_messages SET status = $2, attempts = $3, error = $4, updated_at = $5, sent_at = $6 WHERE id = $1
        """;

    private const string Columns = "id, kind, to_address, account_id, invitation_id, status, attempts, error, created_at, updated_at, sent_at";

    private const string Select = $"""
        SELECT {Columns}
          FROM email.account_messages
         WHERE ($1::text IS NULL OR status = $1)
           AND ($2::text IS NULL OR kind = $2)
           AND ($3::timestamptz IS NULL OR (created_at, id) < ($3, $4))
         ORDER BY created_at DESC, id DESC
         LIMIT $5
        """;

    private const string SelectMany = "SELECT id, status, error, sent_at FROM email.account_messages WHERE id = ANY($1)";

    private const string Trim = """
        DELETE FROM email.account_messages WHERE id IN (
          SELECT id FROM email.account_messages WHERE created_at < $1 LIMIT $2)
        """;

    /// <summary>Adds the row as <c>queued</c> unless it is already there (a repeated run of the same job).</summary>
    public static async Task InsertQueuedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SendAccountEmailPayload payload,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Insert, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(payload.EmailId.Value));
        command.Parameters.Add(EmailSql.Text(payload.Kind));
        command.Parameters.Add(EmailSql.Text(payload.To));
        command.Parameters.Add(EmailSql.NullableUuid(payload.AccountId?.Value));
        command.Parameters.Add(EmailSql.NullableUuid(payload.InvitationId?.Value));
        command.Parameters.Add(EmailSql.Time(payload.RequestedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the row <c>FOR UPDATE</c>, or <see langword="null"/> when it is gone (trimmed).</summary>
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

    /// <summary>One page of rows, newest first; <paramref name="limit"/> rows at most.</summary>
    public static async Task<List<AccountMessageRow>> ListAsync(
        NpgsqlDataSource database,
        string? status,
        string? kind,
        (DateTimeOffset CreatedAt, Guid Id)? before,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Select);
        command.Parameters.Add(EmailSql.Text(status));
        command.Parameters.Add(EmailSql.Text(kind));
        command.Parameters.Add(EmailSql.NullableTime(before?.CreatedAt));
        command.Parameters.Add(EmailSql.Uuid(before?.Id ?? Guid.Empty));
        command.Parameters.Add(EmailSql.Integer(limit));
        var rows = new List<AccountMessageRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new AccountMessageRow(
                EmailId.From(reader.GetGuid(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : AccountId.From(reader.GetGuid(3)),
                reader.IsDBNull(4) ? null : InvitationId.From(reader.GetGuid(4)),
                reader.GetString(5),
                reader.GetInt32(6),
                EmailSql.NullableString(reader, 7),
                EmailSql.Timestamp(reader, 8),
                EmailSql.Timestamp(reader, 9),
                reader.IsDBNull(10) ? null : EmailSql.Timestamp(reader, 10)));
        }

        return rows;
    }

    /// <summary>The status of each ID that has a row.</summary>
    public static async Task<Dictionary<EmailId, Contracts.AccountEmailStatus>> StatusesAsync(
        NpgsqlDataSource database,
        IReadOnlyCollection<EmailId> ids,
        CancellationToken cancellationToken)
    {
        var statuses = new Dictionary<EmailId, Contracts.AccountEmailStatus>();
        if (ids.Count == 0)
        {
            return statuses;
        }

        await using var command = database.CreateCommand(SelectMany);
        command.Parameters.Add(new NpgsqlParameter { Value = ids.Select(i => i.Value).Distinct().ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = EmailId.From(reader.GetGuid(0));
            statuses[id] = new Contracts.AccountEmailStatus(id, reader.GetString(1), EmailSql.NullableString(reader, 2),
                reader.IsDBNull(3) ? null : EmailSql.Timestamp(reader, 3));
        }

        return statuses;
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> rows made before <paramref name="cutOff"/>.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, DateTimeOffset cutOff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Trim, connection);
        command.Parameters.Add(EmailSql.Time(cutOff));
        command.Parameters.Add(EmailSql.Integer(TrimBatchSize));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
