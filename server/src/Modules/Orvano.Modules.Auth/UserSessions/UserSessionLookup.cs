using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>What <c>auth.find_user_session</c> found for a refresh token's hash.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProjectId">Its project.</param>
/// <param name="UserId">Its user.</param>
/// <param name="Previous">Whether the hash matched the previous token rather than the current one.</param>
internal sealed record FoundRefreshToken(UserSessionId SessionId, ProjectId ProjectId, UserId UserId, bool Previous);

/// <summary>What one access token's request needs from the database: its key and its session, both by ID under the wall.</summary>
/// <param name="PublicJwk">The key's public JWK, or <see langword="null"/> when no key has the <c>kid</c>.</param>
/// <param name="KeyRetiresAt">When the key retires, or <see langword="null"/> while it is current.</param>
/// <param name="SessionUserId">The session's user, or <see langword="null"/> when no session has the <c>sid</c>.</param>
/// <param name="LastRefreshedAt">The session's last refresh.</param>
/// <param name="ExpiresAt">The session's absolute limit.</param>
/// <param name="Labels">The session user's labels as stored now (spec 0027), empty when there is no session.</param>
internal sealed record AccessTokenRows(string? PublicJwk, DateTimeOffset? KeyRetiresAt, UserId? SessionUserId, DateTimeOffset LastRefreshedAt, DateTimeOffset ExpiresAt,
    IReadOnlyList<string> Labels);

/// <summary>
/// The reads behind user tokens (spec 0016). It is the only caller of <c>auth.find_user_session</c>, the one read of
/// sessions across projects (<c>FindUserSessionAllowListTests</c>).
/// </summary>
internal sealed class UserSessionLookup(NpgsqlDataSource database)
{
    private const string Find = "SELECT id, project_id, user_id, matched FROM auth.find_user_session($1)";

    private const string ReadForToken = """
        SELECT k.public_jwk::text, k.retires_at, s.user_id, s.last_refreshed_at, s.expires_at, u.labels
        FROM (SELECT 1) AS one
        LEFT JOIN auth.signing_keys k ON k.id = $1
        LEFT JOIN auth.user_sessions s ON s.id = $2
        LEFT JOIN auth.users u ON u.id = s.user_id
        """;

    /// <summary>The session whose current or previous refresh token has this hash, or <see langword="null"/>.</summary>
    public async Task<FoundRefreshToken?> FindByRefreshHashAsync(byte[] hash, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Find);
        command.Parameters.Add(new NpgsqlParameter { Value = hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new FoundRefreshToken(UserSessionId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)), UserId.From(reader.GetGuid(2)), reader.GetString(3) == "previous")
            : null;
    }

    /// <summary>One statement under the project's wall: the signing key by <c>kid</c>, the session by <c>sid</c> and its user's labels.</summary>
    public async Task<AccessTokenRows> ReadForTokenAsync(ProjectId projectId, SigningKeyId kid, UserSessionId sid, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        AccessTokenRows rows;
        await using (var command = new NpgsqlCommand(ReadForToken, connection, transaction))
        {
            command.Parameters.Add(SigningKeyJobs.Uuid(kid.Value));
            command.Parameters.Add(SigningKeyJobs.Uuid(sid.Value));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            rows = new AccessTokenRows(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : UserId.From(reader.GetGuid(2)),
                reader.IsDBNull(3) ? default : reader.GetFieldValue<DateTimeOffset>(3),
                reader.IsDBNull(4) ? default : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? [] : reader.GetFieldValue<string[]>(5));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rows;
    }
}
