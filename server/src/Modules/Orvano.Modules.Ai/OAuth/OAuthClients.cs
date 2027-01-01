using System.Net;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>An OAuth client as the OAuth server reads it.</summary>
internal sealed record OAuthClient(
    OAuthClientId Id, string Kind, string ClientId, string Name, IReadOnlyList<string> RedirectUris, DateTimeOffset? MetadataFetchedAt, DateTimeOffset CreatedAt);

/// <summary>The outcome of a registration or a metadata document store under the instance limits.</summary>
internal enum ClientStoreOutcome
{
    Stored,
    AddressLimited,
    InstanceFull,
}

/// <summary>
/// <c>ai.oauth_clients</c> (spec 0063, AC-5, AC-7): the lookup by <c>client_id</c>, the registration and the upsert of
/// a fetched metadata document, both under the advisory lock <c>ai.oauth_clients</c> with the per address and unused
/// limits. Instance level rows: no project, no wall. No event is written (a named outbox exception).
/// </summary>
internal static class OAuthClients
{
    private const string Columns = "id, kind, client_id, name, redirect_uris, metadata_fetched_at, created_at";

    // A client is in use while a request it started may still yield a code: its pending request and the code's
    // lifetime after it. The cap and the trim never delete such a client (deleting cascades to its requests and codes).
    internal const string NoLiveSignIn = """
        NOT EXISTS (SELECT 1 FROM ai.oauth_requests r WHERE r.client_id = c.id AND r.created_at > $busy_since)
        """;

    public static async Task<OAuthClient?> FindAsync(NpgsqlDataSource database, string clientId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand($"SELECT {Columns} FROM ai.oauth_clients WHERE client_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = clientId, NpgsqlDbType = NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public static async Task<OAuthClient?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, OAuthClientId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM ai.oauth_clients WHERE id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>Several clients by row ID, for the agent token bodies (spec 0063, AC-19).</summary>
    public static async Task<IReadOnlyDictionary<OAuthClientId, OAuthClient>> GetManyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        IReadOnlyCollection<OAuthClientId> ids, CancellationToken cancellationToken)
    {
        var found = new Dictionary<OAuthClientId, OAuthClient>();
        if (ids.Count == 0)
        {
            return found;
        }

        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM ai.oauth_clients WHERE id = ANY($1)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids.Select(i => i.Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var client = Read(reader);
            found[client.Id] = client;
        }

        return found;
    }

    /// <summary>
    /// Registers a client (AC-5, AC-7): at most <paramref name="maxPerAddress"/> per address per rolling hour, and at the
    /// unused cap the oldest unused registered client over an hour old and with no live sign in goes first.
    /// </summary>
    public static async Task<(ClientStoreOutcome Outcome, OAuthClient? Client)> RegisterAsync(NpgsqlDataSource database, string name, IReadOnlyList<string> redirectUris,
        IPAddress? createdIp, int maxPerAddress, int maxUnused, TimeSpan busyWindow, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (createdIp is not null)
        {
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FROM ai.oauth_clients
                WHERE created_ip <<= network(set_masklen($1, CASE WHEN family($1) = 6 THEN 64 ELSE 32 END)) AND created_at > $2
                """, connection, transaction);
            count.Parameters.Add(new NpgsqlParameter { Value = createdIp, NpgsqlDbType = NpgsqlDbType.Inet });
            count.Parameters.Add(new NpgsqlParameter { Value = now.AddHours(-1), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            if ((long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! >= maxPerAddress)
            {
                return (ClientStoreOutcome.AddressLimited, null);
            }
        }

        if (!await MakeRoomAsync(connection, transaction, maxUnused, busyWindow, now, evict: true, cancellationToken).ConfigureAwait(false))
        {
            return (ClientStoreOutcome.InstanceFull, null);
        }

        var id = OAuthClientId.New();
        var client = new OAuthClient(id, OAuthClientKinds.Registered, id.ToString(), name, redirectUris, null, now);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO ai.oauth_clients (id, kind, client_id, name, redirect_uris, created_ip, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $7)
            """, connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter { Value = client.Kind, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = client.ClientId, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = name, NpgsqlDbType = NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = redirectUris.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)createdIp ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
            insert.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (ClientStoreOutcome.Stored, client);
    }

    /// <summary>
    /// Stores a fetched client metadata document (AC-4): updates the row of a known URL, or inserts a new one unless the
    /// instance holds the most unused clients.
    /// </summary>
    public static async Task<(ClientStoreOutcome Outcome, OAuthClient? Client)> StoreMetadataAsync(NpgsqlDataSource database, string url, string name,
        IReadOnlyList<string> redirectUris, int maxUnused, TimeSpan busyWindow, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        bool known;
        await using (var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM ai.oauth_clients WHERE client_id = $1)", connection, transaction))
        {
            exists.Parameters.Add(new NpgsqlParameter { Value = url, NpgsqlDbType = NpgsqlDbType.Text });
            known = (bool)(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!known && !await MakeRoomAsync(connection, transaction, maxUnused, busyWindow, now, evict: false, cancellationToken).ConfigureAwait(false))
        {
            return (ClientStoreOutcome.InstanceFull, null);
        }

        OAuthClient client;
        await using (var upsert = new NpgsqlCommand($"""
            INSERT INTO ai.oauth_clients (id, kind, client_id, name, redirect_uris, metadata_fetched_at, created_at, updated_at)
            VALUES ($1, '{OAuthClientKinds.MetadataDocument}', $2, $3, $4, $5, $5, $5)
            ON CONFLICT (client_id) DO UPDATE SET name = excluded.name, redirect_uris = excluded.redirect_uris,
              metadata_fetched_at = excluded.metadata_fetched_at, updated_at = excluded.updated_at
            WHERE ai.oauth_clients.kind = '{OAuthClientKinds.MetadataDocument}'
            RETURNING {Columns}
            """, connection, transaction))
        {
            upsert.Parameters.Add(new NpgsqlParameter { Value = OAuthClientId.New().Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            upsert.Parameters.Add(new NpgsqlParameter { Value = url, NpgsqlDbType = NpgsqlDbType.Text });
            upsert.Parameters.Add(new NpgsqlParameter { Value = name, NpgsqlDbType = NpgsqlDbType.Text });
            upsert.Parameters.Add(new NpgsqlParameter { Value = redirectUris.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            upsert.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await using var reader = await upsert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (ClientStoreOutcome.InstanceFull, null);
            }

            client = Read(reader);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (ClientStoreOutcome.Stored, client);
    }

    /// <summary>Records that the client got a token (AC-14). No event: a named outbox exception.</summary>
    public static async Task TouchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OAuthClientId id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE ai.oauth_clients SET last_used_at = $2 WHERE id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('ai.oauth_clients'))", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // True when there is room for one more unused client, after deleting the oldest evictable one when allowed.
    private static async Task<bool> MakeRoomAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int maxUnused, TimeSpan busyWindow,
        DateTimeOffset now, bool evict, CancellationToken cancellationToken)
    {
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM ai.oauth_clients WHERE last_used_at IS NULL", connection, transaction))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! < maxUnused)
            {
                return true;
            }
        }

        if (!evict)
        {
            return false;
        }

        while (true)
        {
            await using var oldest = new NpgsqlCommand($"""
                SELECT c.id FROM ai.oauth_clients c
                WHERE c.kind = '{OAuthClientKinds.Registered}' AND c.last_used_at IS NULL AND c.created_at < $1
                  AND {NoLiveSignIn.Replace("$busy_since", "$2", StringComparison.Ordinal)}
                ORDER BY c.created_at, c.id LIMIT 1 FOR UPDATE SKIP LOCKED
                """, connection, transaction);
            oldest.Parameters.Add(new NpgsqlParameter { Value = now.AddHours(-1), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            oldest.Parameters.Add(new NpgsqlParameter { Value = now - busyWindow, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            if (await oldest.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not Guid id)
            {
                return false;
            }

            // None deleted: a sign in with this client began just before it was locked, so the next oldest goes.
            if (await DeleteLockedAsync(connection, transaction, [id], now - busyWindow, cancellationToken).ConfigureAwait(false) == 1)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Deletes the clients the caller holds locked <c>FOR UPDATE</c>, except one a sign in began with after the statement
    /// that locked it took its view of the requests. Under the lock no further request can name the client, so this
    /// second look is final.
    /// </summary>
    public static async Task<int> DeleteLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] ids, DateTimeOffset busySince,
        CancellationToken cancellationToken)
    {
        await using var delete = new NpgsqlCommand($"""
            DELETE FROM ai.oauth_clients c WHERE c.id = ANY($1) AND {NoLiveSignIn.Replace("$busy_since", "$2", StringComparison.Ordinal)}
            """, connection, transaction);
        delete.Parameters.Add(new NpgsqlParameter { Value = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        delete.Parameters.Add(new NpgsqlParameter { Value = busySince, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        return await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static OAuthClient Read(NpgsqlDataReader reader) =>
        new(OAuthClientId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetFieldValue<string[]>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6));
}
