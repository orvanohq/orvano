using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>One <c>ai.oauth_codes</c> row (spec 0063, AC-11), as the exchange reads it.</summary>
internal sealed record OAuthCode(
    byte[] CodeHash, ProjectId ProjectId, OrganizationId OrganizationId, OAuthClientId ClientId, string RedirectUri, string CodeChallenge, string Resource,
    string Name, IReadOnlyList<string> Scopes, int LifetimeSeconds, bool DryRunOnly, AccountId IssuedBy, DateTimeOffset DecidedAt, DateTimeOffset ExpiresAt,
    DateTimeOffset? UsedAt, AgentTokenId? AgentTokenId);

/// <summary>
/// <c>ai.oauth_codes</c> (spec 0063): behind the project wall, so every statement runs in a transaction whose
/// <c>orvano.project_id</c> is the code's project. The only read across projects is <c>ai.find_oauth_code</c>, by the
/// hash of a code a client sent; only this folder and <c>Persistence/</c> name it (<c>OAuthFunctionAllowListTests</c>).
/// </summary>
internal static class OAuthCodes
{
    /// <summary>The code's project and organization, or <see langword="null"/> when no code has this hash.</summary>
    public static async Task<(ProjectId ProjectId, OrganizationId OrganizationId)?> FindProjectAsync(NpgsqlDataSource database, byte[] codeHash,
        CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand($"SELECT project_id, organization_id FROM ai.{AiDbContext.FindOAuthCode}($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = codeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (ProjectId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)))
            : null;
    }

    /// <summary>Inserts an approved code, in the approve's transaction under the project's wall.</summary>
    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OAuthCode code, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO ai.oauth_codes (code_hash, project_id, organization_id, client_id, redirect_uri, code_challenge, resource, name, scopes,
                                        lifetime_seconds, dry_run_only, issued_by, decided_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = code.CodeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = code.ProjectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = code.OrganizationId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = code.ClientId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = code.RedirectUri, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = code.CodeChallenge, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = code.Resource, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = code.Name, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = code.Scopes.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = code.LifetimeSeconds, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = code.DryRunOnly, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(new NpgsqlParameter { Value = code.IssuedBy.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = code.DecidedAt, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = code.ExpiresAt, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Locks the code row (<c>FOR UPDATE</c>) in the exchange's transaction under the project's wall.</summary>
    public static async Task<OAuthCode?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT code_hash, project_id, organization_id, client_id, redirect_uri, code_challenge, resource, name, scopes, lifetime_seconds,
                   dry_run_only, issued_by, decided_at, expires_at, used_at, agent_token_id
            FROM ai.oauth_codes WHERE code_hash = $1 FOR UPDATE
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = codeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new OAuthCode(
            reader.GetFieldValue<byte[]>(0), ProjectId.From(reader.GetGuid(1)), OrganizationId.From(reader.GetGuid(2)), OAuthClientId.From(reader.GetGuid(3)),
            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetFieldValue<string[]>(8), reader.GetInt32(9),
            reader.GetBoolean(10), AccountId.From(reader.GetGuid(11)), reader.GetFieldValue<DateTimeOffset>(12), reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14), reader.IsDBNull(15) ? null : AgentTokenId.From(reader.GetGuid(15)));
    }

    /// <summary>Marks the locked code used, with the token a passing exchange issued.</summary>
    public static async Task MarkUsedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] codeHash, AgentTokenId? tokenId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE ai.oauth_codes SET used_at = $2, agent_token_id = $3 WHERE code_hash = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = codeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)tokenId?.Value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
