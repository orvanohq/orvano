using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// A row of <c>auth.oauth_flows</c> (spec 0022): a sign in from its start to its use. It holds only the hash of its
/// state and, once the provider sent the browser back, the hash of its one time code with the provider's claims.
/// </summary>
internal sealed record OAuthFlow(
    byte[] StateHash,
    ProjectId ProjectId,
    string Provider,
    string RedirectUrl,
    string CodeChallenge,
    string CallbackUrl,
    bool CreateUser,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    byte[]? CodeHash,
    string? Subject,
    string? Email,
    bool? EmailVerified,
    string? Name,
    DateTimeOffset? AuthorizedAt)
{
    /// <summary>Whether the provider already sent the browser back for this flow.</summary>
    public bool IsAuthorized => CodeHash is not null;
}

/// <summary>What the provider proved at the callback, stored on the flow until the app's sign in uses it.</summary>
internal sealed record ProviderClaims(string Subject, string? Email, bool EmailVerified, string? Name);

/// <summary>
/// <c>auth.oauth_flows</c>, raw Npgsql in the caller's transaction under the project's wall, except
/// <see cref="FindProjectAsync"/>, the only caller of <c>auth.find_oauth_flow</c> (spec 0022, AC-15). The rows write no
/// event: the start, the callback, the sign in and the trim are a named exception to the outbox rule.
/// </summary>
internal static class OAuthFlowStore
{
    private const string Columns = """
        state_hash, project_id, provider, redirect_url, code_challenge, callback_url, create_user, created_at, expires_at,
        code_hash, subject, email, email_verified, name, authorized_at
        """;

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OAuthFlow flow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(flow);
        await using var command = new NpgsqlCommand("""
            INSERT INTO auth.oauth_flows (state_hash, project_id, provider, redirect_url, code_challenge, callback_url, create_user, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            """, connection, transaction);
        command.Parameters.Add(Bytes(flow.StateHash));
        command.Parameters.Add(UserSessionRows.Uuid(flow.ProjectId.Value));
        command.Parameters.Add(OAuthProviderStore.Text(flow.Provider));
        command.Parameters.Add(OAuthProviderStore.Text(flow.RedirectUrl));
        command.Parameters.Add(OAuthProviderStore.Text(flow.CodeChallenge));
        command.Parameters.Add(OAuthProviderStore.Text(flow.CallbackUrl));
        command.Parameters.Add(new NpgsqlParameter { Value = flow.CreateUser, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(UserSessionRows.Time(flow.CreatedAt));
        command.Parameters.Add(UserSessionRows.Time(flow.ExpiresAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The project and provider of the flow whose state has this hash, through the <c>SECURITY DEFINER</c> function: the
    /// callback has no project header, so this is its one read across projects.
    /// </summary>
    public static async Task<(ProjectId ProjectId, string Provider)?> FindProjectAsync(NpgsqlDataSource database, byte[] stateHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var command = database.CreateCommand("SELECT project_id, provider FROM auth.find_oauth_flow($1)");
        command.Parameters.Add(Bytes(stateHash));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (ProjectId.From(reader.GetGuid(0)), reader.GetString(1)) : null;
    }

    /// <summary>The flow by its state hash, locked <c>FOR UPDATE</c>, or <see langword="null"/> (the wall picks the project).</summary>
    public static async Task<OAuthFlow?> LockByStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] stateHash, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.oauth_flows WHERE state_hash = $1 FOR UPDATE", connection, transaction);
        command.Parameters.Add(Bytes(stateHash));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The flow by the hash of its one time code, optionally locked, or <see langword="null"/> (the wall picks the project).</summary>
    public static async Task<OAuthFlow?> FindByCodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.oauth_flows WHERE code_hash = $1{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(Bytes(codeHash));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores the one time code and the claims on a flow not yet authorized; answers whether it did.</summary>
    public static async Task<bool> AuthorizeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] stateHash, byte[] codeHash,
        ProviderClaims claims, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        await using var command = new NpgsqlCommand("""
            UPDATE auth.oauth_flows SET code_hash = $2, subject = $3, email = $4, email_verified = $5, name = $6, authorized_at = $7, expires_at = $8
            WHERE state_hash = $1 AND code_hash IS NULL
            """, connection, transaction);
        command.Parameters.Add(Bytes(stateHash));
        command.Parameters.Add(Bytes(codeHash));
        command.Parameters.Add(OAuthProviderStore.Text(claims.Subject));
        command.Parameters.Add(OAuthProviderStore.NullableText(claims.Email));
        command.Parameters.Add(new NpgsqlParameter { Value = claims.EmailVerified, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(OAuthProviderStore.NullableText(claims.Name));
        command.Parameters.Add(UserSessionRows.Time(now));
        command.Parameters.Add(UserSessionRows.Time(expiresAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes the flow while it is still not authorized, so a failed callback never undoes one that won.</summary>
    public static async Task<bool> DeleteStartedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] stateHash, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.oauth_flows WHERE state_hash = $1 AND code_hash IS NULL", connection, transaction);
        command.Parameters.Add(Bytes(stateHash));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes the flow by its state hash, whatever its state.</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] stateHash, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.oauth_flows WHERE state_hash = $1", connection, transaction);
        command.Parameters.Add(Bytes(stateHash));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the flow by its code hash: a used code, a refusal, or a wrong verifier.</summary>
    public static async Task DeleteByCodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.oauth_flows WHERE code_hash = $1", connection, transaction);
        command.Parameters.Add(Bytes(codeHash));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OAuthFlow?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new OAuthFlow(
            reader.GetFieldValue<byte[]>(0), ProjectId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetBoolean(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<byte[]>(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetBoolean(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14));
    }

    private static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };
}
