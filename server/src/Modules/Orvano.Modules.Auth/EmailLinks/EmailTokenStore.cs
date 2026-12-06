using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.EmailLinks;

/// <summary>A stored email token: whose it is, the address it went to, and its times. The hash stays in the row.</summary>
internal sealed record EmailTokenRow(UserId UserId, string Kind, string EmailNormalized, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    /// <summary>Whether the token still works for a user whose current normalized email is <paramref name="userEmail"/>.</summary>
    public bool IsCurrentFor(string? userEmail, DateTimeOffset now) =>
        now < ExpiresAt && userEmail is not null && string.Equals(EmailNormalized, userEmail, StringComparison.Ordinal);
}

/// <summary>
/// <c>auth.email_tokens</c> (spec 0018), raw Npgsql in the caller's transaction under the project's wall: one current
/// token per user and kind, replaced by a newer one, deleted when used.
/// </summary>
internal static class EmailTokenStore
{
    private const string Columns = "user_id, kind, email_normalized, created_at, expires_at";

    /// <summary>When the user's token of this kind was made, or <see langword="null"/>; an expired row still counts.</summary>
    public static async Task<DateTimeOffset?> CreatedAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, string kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT created_at FROM auth.email_tokens WHERE user_id = $1 AND kind = $2", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        command.Parameters.Add(Text(kind));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime created
            ? new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc))
            : null;
    }

    /// <summary>Stores a new token for the user and kind, replacing any older one (its link stops working).</summary>
    public static async Task ReplaceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, UserId userId, string kind,
        EmailToken token, string emailNormalized, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO auth.email_tokens (user_id, kind, project_id, token_hash, email_normalized, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (user_id, kind) DO UPDATE SET token_hash = EXCLUDED.token_hash, email_normalized = EXCLUDED.email_normalized,
              created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        command.Parameters.Add(Text(kind));
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = token.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(Text(emailNormalized));
        command.Parameters.Add(UserSessionRows.Time(now));
        command.Parameters.Add(UserSessionRows.Time(expiresAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The row of this kind whose hash matches <paramref name="token"/>, optionally locked, or <see langword="null"/>.</summary>
    public static async Task<EmailTokenRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailToken token, string kind, bool forUpdate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM auth.email_tokens WHERE token_hash = $1 AND kind = $2{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = token.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(Text(kind));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new EmailTokenRow(UserId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4));
    }

    /// <summary>Deletes every email token of the user (a completed reset), or only those of one kind.</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, string? kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            kind is null ? "DELETE FROM auth.email_tokens WHERE user_id = $1" : "DELETE FROM auth.email_tokens WHERE user_id = $1 AND kind = $2", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        if (kind is not null)
        {
            command.Parameters.Add(Text(kind));
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };
}
