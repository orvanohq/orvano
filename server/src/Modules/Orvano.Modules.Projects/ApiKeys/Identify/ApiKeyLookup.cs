using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>What <c>projects.find_api_key</c> answers for one secret hash.</summary>
internal sealed record FoundApiKey(
    ApiKeyId Id,
    ProjectId ProjectId,
    OrganizationId OrganizationId,
    string Name,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

/// <summary>
/// Finds a key by the hash of its secret (spec 0013, "Key identify", step 7) through the one read of keys across
/// projects, <c>projects.find_api_key</c>, on the app login. This folder is the only place that names the function
/// (<c>FindApiKeyAllowListTests</c>).
/// </summary>
internal sealed class ApiKeyLookup(NpgsqlDataSource database)
{
    private const string Sql =
        "SELECT id, project_id, organization_id, name, scopes, expires_at, revoked_at, last_used_at FROM projects.find_api_key($1)";

    /// <summary>The key, or <see langword="null"/> when no key has this hash. Database failures throw.</summary>
    public async Task<FoundApiKey?> FindAsync(byte[] secretHash, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Sql);
        command.Parameters.Add(new NpgsqlParameter { Value = secretHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new FoundApiKey(
            ApiKeyId.From(reader.GetGuid(0)),
            ProjectId.From(reader.GetGuid(1)),
            OrganizationId.From(reader.GetGuid(2)),
            reader.GetString(3),
            reader.GetFieldValue<string[]>(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7));
    }
}
