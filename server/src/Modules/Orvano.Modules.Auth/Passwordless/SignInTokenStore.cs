using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>The kinds of sign in token (spec 0021), each also the session's <c>sign_in_method</c>.</summary>
internal static class SignInTokenKinds
{
    /// <summary>A link with an <c>ore_</c> token, stored as its SHA-256.</summary>
    public const string MagicLink = UserSession.MagicLinkMethod;

    /// <summary>A six digit code, stored as its keyed hash.</summary>
    public const string Passcode = UserSession.PasscodeMethod;
}

/// <summary>A stored sign in token. Its hash is kept for the use step's second check and never leaves the module.</summary>
internal sealed record SignInToken(string EmailNormalized, string Kind, string Email, byte[] TokenHash, bool CreateUser, int FailedAttempts,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    /// <summary>Whether the token still works: unexpired and, for a code, under 5 wrong tries.</summary>
    public bool IsUsable(DateTimeOffset now) => now < ExpiresAt && FailedAttempts < Passcode.MaxFailedAttempts;
}

/// <summary>What a send did: stored a new token, or found one younger than the resend rule allows.</summary>
internal readonly record struct SignInTokenIssue(bool Issued, DateTimeOffset CreatedAt);

/// <summary>
/// <c>auth.sign_in_tokens</c> (spec 0021), raw Npgsql in the caller's transaction under the project's wall: at most one
/// token per project, normalized email and kind, replaced by a newer send, deleted (with the email's other kind) when
/// used, and trimmed a day after it expires.
/// </summary>
internal static class SignInTokenStore
{
    /// <summary>The least time between two sends of one kind to one email.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);

    private const string Columns = "email_normalized, kind, email, token_hash, create_user, failed_attempts, created_at, expires_at";

    // The resend rule as one statement: a conflicting row younger than 60 seconds is left alone and returns nothing.
    // The statement locks the conflicting row, so two parallel first sends take turns and the second one sees the first.
    private const string Issue = """
        INSERT INTO auth.sign_in_tokens (project_id, email_normalized, kind, email, token_hash, create_user, failed_attempts, created_at, expires_at)
        VALUES ($1, $2, $3, $4, $5, $6, 0, $7, $8)
        ON CONFLICT (project_id, email_normalized, kind) DO UPDATE SET email = EXCLUDED.email, token_hash = EXCLUDED.token_hash,
          create_user = EXCLUDED.create_user, failed_attempts = 0, created_at = EXCLUDED.created_at, expires_at = EXCLUDED.expires_at
        WHERE sign_in_tokens.created_at <= $9
        RETURNING created_at
        """;

    /// <summary>
    /// Stores a new token for the email and kind, replacing an older one, unless the current one was made less than
    /// <see cref="ResendAfter"/> ago; then nothing changes and the answer carries that token's <c>created_at</c>.
    /// </summary>
    public static async Task<SignInTokenIssue> IssueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        string emailNormalized, string kind, string email, byte[] tokenHash, bool createUser, DateTimeOffset now, DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(Issue, connection, transaction))
        {
            command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
            command.Parameters.Add(Text(emailNormalized));
            command.Parameters.Add(Text(kind));
            command.Parameters.Add(Text(email));
            command.Parameters.Add(Bytes(tokenHash));
            command.Parameters.Add(new NpgsqlParameter { Value = createUser, NpgsqlDbType = NpgsqlDbType.Boolean });
            command.Parameters.Add(UserSessionRows.Time(now));
            command.Parameters.Add(UserSessionRows.Time(expiresAt));
            command.Parameters.Add(UserSessionRows.Time(now - ResendAfter));
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime)
            {
                return new SignInTokenIssue(true, now);
            }
        }

        var current = await FindAsync(connection, transaction, projectId, emailNormalized, kind, forUpdate: false, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The send's upsert returned nothing, so a younger token must exist.");
        return new SignInTokenIssue(false, current.CreatedAt);
    }

    /// <summary>The token of this kind whose hash matches, with no lock, or <see langword="null"/> (the wall picks the project).</summary>
    public static async Task<SignInToken?> FindByHashAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] tokenHash, string kind,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.sign_in_tokens WHERE token_hash = $1 AND kind = $2", connection, transaction);
        command.Parameters.Add(Bytes(tokenHash));
        command.Parameters.Add(Text(kind));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The email's token of this kind, optionally locked, or <see langword="null"/>.</summary>
    public static async Task<SignInToken?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        string emailNormalized, string kind, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM auth.sign_in_tokens WHERE project_id = $1 AND email_normalized = $2 AND kind = $3{(forUpdate ? " FOR UPDATE" : "")}",
            connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(emailNormalized));
        command.Parameters.Add(Text(kind));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Locks both of the email's tokens in one ordered statement, so a link and a code used at once take their locks
    /// in the same order and cannot deadlock. Returns the rows found.
    /// </summary>
    public static async Task<List<SignInToken>> LockEmailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        string emailNormalized, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM auth.sign_in_tokens WHERE project_id = $1 AND email_normalized = $2 ORDER BY kind FOR UPDATE", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(emailNormalized));
        var rows = new List<SignInToken>(2);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>Adds one wrong try to the email's code (at most <see cref="Passcode.MaxFailedAttempts"/>) and returns the new count.</summary>
    public static async Task<int> CountMissAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string emailNormalized,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE auth.sign_in_tokens SET failed_attempts = LEAST(failed_attempts + 1, {Passcode.MaxFailedAttempts})
            WHERE project_id = $1 AND email_normalized = $2 AND kind = $3
            RETURNING failed_attempts
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(emailNormalized));
        command.Parameters.Add(Text(SignInTokenKinds.Passcode));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int count ? count : Passcode.MaxFailedAttempts;
    }

    /// <summary>Deletes every sign in token of the email in the project (both kinds): one proof ends every pending proof.</summary>
    public static async Task DeleteEmailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string emailNormalized,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.sign_in_tokens WHERE project_id = $1 AND email_normalized = $2", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(emailNormalized));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SignInToken?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static SignInToken Read(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<byte[]>(3), reader.GetBoolean(4), reader.GetInt32(5),
        reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7));

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };
}
