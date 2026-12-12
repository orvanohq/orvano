using System.Net;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>One <c>ai.oauth_requests</c> row (spec 0063, AC-9).</summary>
internal sealed record OAuthRequest(
    byte[] HandleHash, OAuthClientId ClientId, string RedirectUri, string CodeChallenge, string? State, IReadOnlyList<string> RequestedScopes,
    string Resource, IPAddress? ClientIp, string? UserAgent, string Status, AccountId? DecidedBy, DateTimeOffset? DecidedAt,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>A request to store.</summary>
internal sealed record NewOAuthRequest(
    OAuthClientId ClientId, string RedirectUri, string CodeChallenge, string? State, IReadOnlyList<string> RequestedScopes, string Resource,
    IPAddress? ClientIp, string? UserAgent);

/// <summary>
/// <c>ai.oauth_requests</c> (spec 0063, AC-9): the insert under the advisory lock <c>ai.oauth_requests</c> with the
/// pending limits, the lookup and the lock by the handle's hash, and the decision. Instance level rows: no project, no
/// wall. The insert writes no event (a named outbox exception); approve and deny write theirs.
/// </summary>
internal static class OAuthRequestStore
{
    private const string Columns =
        "handle_hash, client_id, redirect_uri, code_challenge, state, requested_scopes, resource, client_ip, user_agent, status, decided_by, decided_at, created_at, expires_at";

    /// <summary>
    /// Stores a request and answers its handle, or <see langword="null"/> when the address already holds
    /// <paramref name="maxPerAddress"/> pending ones. At <paramref name="maxPending"/> the oldest pending request goes.
    /// </summary>
    public static async Task<string?> InsertAsync(NpgsqlDataSource database, NewOAuthRequest request, int maxPerAddress, int maxPending,
        DateTimeOffset now, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var @lock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('ai.oauth_requests'))", connection, transaction))
        {
            await @lock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (request.ClientIp is not null)
        {
            await using var count = new NpgsqlCommand($"""
                SELECT count(*) FROM ai.oauth_requests
                WHERE status = '{OAuthRequestStatuses.Pending}' AND expires_at > $2
                  AND client_ip <<= network(set_masklen($1, CASE WHEN family($1) = 6 THEN 64 ELSE 32 END))
                """, connection, transaction);
            count.Parameters.Add(new NpgsqlParameter { Value = request.ClientIp, NpgsqlDbType = NpgsqlDbType.Inet });
            count.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            if ((long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! >= maxPerAddress)
            {
                return null;
            }
        }

        await using (var evict = new NpgsqlCommand($"""
            DELETE FROM ai.oauth_requests WHERE handle_hash IN (
              SELECT handle_hash FROM ai.oauth_requests
              WHERE status = '{OAuthRequestStatuses.Pending}' AND expires_at > $1
              ORDER BY created_at DESC, handle_hash DESC
              OFFSET $2 - 1)
            """, connection, transaction))
        {
            // Keeps the newest maxPending - 1 pending requests, so the insert makes maxPending.
            evict.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            evict.Parameters.Add(new NpgsqlParameter { Value = (long)maxPending, NpgsqlDbType = NpgsqlDbType.Bigint });
            await evict.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var (handle, hash) = OAuthSecrets.New();
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO ai.oauth_requests (handle_hash, client_id, redirect_uri, code_challenge, state, requested_scopes, resource, client_ip, user_agent, status, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, '{OAuthRequestStatuses.Pending}', $10, $11)
            """, connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = hash, NpgsqlDbType = NpgsqlDbType.Bytea });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.ClientId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.RedirectUri, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.CodeChallenge, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)request.State ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.RequestedScopes.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = request.Resource, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)request.ClientIp ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)request.UserAgent ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            insert.Parameters.Add(new NpgsqlParameter { Value = now + lifetime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return handle;
    }

    /// <summary>The request with this handle hash, in any state, or <see langword="null"/>.</summary>
    public static async Task<OAuthRequest?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, byte[] handleHash, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM ai.oauth_requests WHERE handle_hash = $1{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = handleHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new OAuthRequest(
            reader.GetFieldValue<byte[]>(0), OAuthClientId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<string[]>(5), reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<IPAddress>(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetString(9),
            reader.IsDBNull(10) ? null : AccountId.From(reader.GetGuid(10)), reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetFieldValue<DateTimeOffset>(12), reader.GetFieldValue<DateTimeOffset>(13));
    }

    /// <summary>Records the decision on a pending request the caller holds locked.</summary>
    public static async Task DecideAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, byte[] handleHash, string status, AccountId decidedBy,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE ai.oauth_requests SET status = $2, decided_by = $3, decided_at = $4 WHERE handle_hash = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = handleHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = status, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = decidedBy.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
