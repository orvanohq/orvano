using System.Data.Common;
using System.Net;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>The statuses of a CLI sign in request (spec 0031, "State transitions").</summary>
internal static class CliLoginStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
}

/// <summary>One CLI sign in request, as the store read it. It never holds either code.</summary>
internal sealed record CliLoginRequestRow(
    Guid Id,
    string Status,
    AccountId? AccountId,
    string ClientName,
    IPAddress? ClientIp,
    int IntervalSeconds,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastPolledAt,
    DateTimeOffset? DecidedAt)
{
    public bool IsLive(DateTimeOffset now) => ExpiresAt > now;
}

/// <summary>How many live pending requests a scope holds, and when the oldest of them expires.</summary>
internal readonly record struct PendingCount(int Count, DateTimeOffset? OldestExpiresAt);

/// <summary>
/// <c>auth.cli_logins</c> (spec 0031), by raw SQL on the caller's open connection and transaction. Its writes are a
/// named outbox exception: start, polls, the delete at exchange and the trim write no event.
/// </summary>
internal static class CliLoginStore
{
    private const string Columns = "id, status, account_id, client_name, client_ip, interval_seconds, created_at, expires_at, last_polled_at, decided_at";

    public const int TrimBatchSize = 1_000;

    /// <summary>Serializes starts from one address (or <c>/64</c>), so its count and insert cannot interleave.</summary>
    public static async Task LockAddressAsync(DbConnection connection, DbTransaction transaction, string? network, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('orvano.cli_login:' || $1))");
        command.Parameters.Add(new NpgsqlParameter { Value = network ?? "unknown", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Live pending requests from one network (an <c>inet</c> text from <see cref="CliLoginCodes.ThrottleNetwork"/>), or with no address.</summary>
    public static Task<PendingCount> CountPendingAsync(DbConnection connection, DbTransaction transaction, string? network, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var command = Command(connection, transaction, network is null
            ? "SELECT count(*)::int, min(expires_at) FROM auth.cli_logins WHERE status = 'pending' AND expires_at > $1 AND client_ip IS NULL"
            : "SELECT count(*)::int, min(expires_at) FROM auth.cli_logins WHERE status = 'pending' AND expires_at > $1 AND client_ip <<= $2::inet");
        command.Parameters.Add(Time(now));
        if (network is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = network, NpgsqlDbType = NpgsqlDbType.Text });
        }

        return CountAsync(command, cancellationToken);
    }

    /// <summary>Live pending requests on the whole instance.</summary>
    public static Task<PendingCount> CountAllPendingAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var command = Command(connection, transaction, "SELECT count(*)::int, min(expires_at) FROM auth.cli_logins WHERE status = 'pending' AND expires_at > $1");
        command.Parameters.Add(Time(now));
        return CountAsync(command, cancellationToken);
    }

    /// <summary>
    /// Inserts a pending request. <see langword="false"/> when a code's hash collided with a stored one (the unique
    /// indexes); the caller makes new codes. A savepoint keeps the transaction usable after a collision.
    /// </summary>
    public static async Task<bool> TryInsertAsync(DbConnection connection, DbTransaction transaction, Guid id, byte[] deviceCodeHash, byte[] userCodeHash, string clientName,
        IPAddress? clientIp, string? userAgent, int intervalSeconds, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var npgsql = (NpgsqlTransaction)transaction;
        await npgsql.SaveAsync("cli_login_insert", cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, transaction, """
            INSERT INTO auth.cli_logins (id, device_code_hash, user_code_hash, status, client_name, client_ip, user_agent, interval_seconds, created_at, expires_at)
            VALUES ($1, $2, $3, 'pending', $4, $5, $6, $7, $8, $9)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = deviceCodeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = userCodeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = clientName, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)clientIp ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)userAgent ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = intervalSeconds, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(Time(now));
        command.Parameters.Add(Time(expiresAt));
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await npgsql.ReleaseAsync("cli_login_insert", cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await npgsql.RollbackAsync("cli_login_insert", cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    public static async Task<CliLoginRequestRow?> FindByUserCodeAsync(DbConnection connection, DbTransaction? transaction, byte[] userCodeHash, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"SELECT {Columns} FROM auth.cli_logins WHERE user_code_hash = $1" + (forUpdate ? " FOR UPDATE" : ""));
        command.Parameters.Add(new NpgsqlParameter { Value = userCodeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The request holding this device code's hash, locked or only read.</summary>
    public static async Task<CliLoginRequestRow?> FindByDeviceCodeAsync(DbConnection connection, DbTransaction transaction, byte[] deviceCodeHash, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, $"SELECT {Columns} FROM auth.cli_logins WHERE device_code_hash = $1" + (forUpdate ? " FOR UPDATE" : ""));
        command.Parameters.Add(new NpgsqlParameter { Value = deviceCodeHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public static async Task DecideAsync(DbConnection connection, DbTransaction transaction, Guid id, string status, AccountId accountId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "UPDATE auth.cli_logins SET status = $2, account_id = $3, decided_at = $4 WHERE id = $1 AND status = 'pending'");
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = status, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Time(now));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("A locked pending CLI sign in request could not be decided.");
        }
    }

    /// <summary>Records a poll, and its new interval.</summary>
    public static async Task PolledAsync(DbConnection connection, DbTransaction transaction, Guid id, DateTimeOffset now, int intervalSeconds, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "UPDATE auth.cli_logins SET last_polled_at = $2, interval_seconds = $3 WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Time(now));
        command.Parameters.Add(new NpgsqlParameter { Value = intervalSeconds, NpgsqlDbType = NpgsqlDbType.Integer });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(DbConnection connection, DbTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "DELETE FROM auth.cli_logins WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an account's decided requests (spec 0031, AC-5): run before its sessions are ended.</summary>
    public static async Task<int> DeleteForAccountAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "DELETE FROM auth.cli_logins WHERE account_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> requests that expired more than a day before <paramref name="now"/>.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            DELETE FROM auth.cli_logins WHERE id IN (
                SELECT id FROM auth.cli_logins WHERE expires_at < $1 - interval '1 day' LIMIT {TrimBatchSize})
            """, connection);
        command.Parameters.Add(Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PendingCount> CountAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command)
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new PendingCount(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
        }
    }

    private static async Task<CliLoginRequestRow?> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new CliLoginRequestRow(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : AccountId.From(reader.GetGuid(2)),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<IPAddress>(4),
            reader.GetInt32(5),
            reader.GetFieldValue<DateTimeOffset>(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static NpgsqlCommand Command(DbConnection connection, DbTransaction? transaction, string sql) =>
        new(sql, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };
}
