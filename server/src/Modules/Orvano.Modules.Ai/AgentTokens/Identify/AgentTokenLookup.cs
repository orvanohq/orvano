using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens.Identify;

/// <summary>What <c>ai.find_agent_token</c> answers for one token hash.</summary>
internal sealed record FoundAgentToken(
    AgentTokenId Id,
    ProjectId ProjectId,
    OrganizationId OrganizationId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    AccountId IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

/// <summary>
/// Finds a token by the hash of its text (spec 0033, "Agent identify", step 4) through the one read of tokens across
/// projects, <c>ai.find_agent_token</c>, on the app login. This folder is the only place that names the function
/// (<c>AgentTokenFunctionAllowListTests</c>).
/// </summary>
internal sealed class AgentTokenLookup(NpgsqlDataSource database)
{
    private const string Sql =
        "SELECT id, project_id, organization_id, name, scopes, dry_run_only, issued_by, expires_at, revoked_at, last_used_at FROM ai.find_agent_token($1)";

    /// <summary>The token, or <see langword="null"/> when no token has this hash. Database failures throw.</summary>
    public async Task<FoundAgentToken?> FindAsync(byte[] secretHash, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Sql);
        command.Parameters.Add(new NpgsqlParameter { Value = secretHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new FoundAgentToken(
            AgentTokenId.From(reader.GetGuid(0)),
            ProjectId.From(reader.GetGuid(1)),
            OrganizationId.From(reader.GetGuid(2)),
            reader.GetString(3),
            reader.GetFieldValue<string[]>(4),
            reader.GetBoolean(5),
            AccountId.From(reader.GetGuid(6)),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));
    }
}
