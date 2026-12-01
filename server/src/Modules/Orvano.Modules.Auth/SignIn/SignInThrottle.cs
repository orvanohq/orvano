using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;

namespace Orvano.Modules.Auth.SignIn;

/// <summary>What reserving a sign in attempt found.</summary>
internal abstract record Reservation
{
    private Reservation()
    {
    }

    /// <summary>The email was locked before this attempt: answer <c>429</c>, run no hash, write no audit row.</summary>
    public sealed record Locked(TimeSpan RetryAfter) : Reservation;

    /// <summary>The attempt is counted. <paramref name="LockedNow"/> is set when this attempt reached the limit.</summary>
    public sealed record Counted(bool LockedNow) : Reservation;
}

/// <summary>
/// The sign in throttle (spec 0010, "Sign in", step 2): every attempt for an email is counted before its password is
/// checked, in one atomic upsert on a connection of its own, committed at once (no event: bookkeeping, also in a dry
/// run). The attempt that reaches <c>Auth:SignIn:MaxFailures</c> within <c>Auth:SignIn:FailureWindow</c> locks the email
/// for one window from that attempt. A success deletes the row. The open connection is kept for the failure's audit
/// row and the success's delete.
/// </summary>
internal sealed class SignInThrottle(NpgsqlDataSource database, IOptions<AuthOptions> options, TimeProvider time)
{
    // The WHERE on DO UPDATE leaves a locked row alone and returns no row, so "locked before" is decided atomically
    // under the row lock. A window that started a full window ago (its lock, if any, has ended) starts over.
    private const string Reserve = """
        INSERT INTO auth.sign_in_failures AS f (email_key, failures, window_started_at, locked_until)
        VALUES ($1, 1, $2, CASE WHEN $3 <= 1 THEN $2 + $4 END)
        ON CONFLICT (email_key) DO UPDATE SET
          failures = CASE WHEN f.window_started_at <= $2 - $4 THEN 1 ELSE f.failures + 1 END,
          window_started_at = CASE WHEN f.window_started_at <= $2 - $4 THEN $2 ELSE f.window_started_at END,
          locked_until = CASE WHEN (CASE WHEN f.window_started_at <= $2 - $4 THEN 1 ELSE f.failures + 1 END) >= $3 THEN $2 + $4 END
        WHERE f.locked_until IS NULL OR f.locked_until <= $2
        RETURNING locked_until
        """;

    private const string ReadLock = "SELECT locked_until FROM auth.sign_in_failures WHERE email_key = $1";

    /// <summary>Counts one attempt for <paramref name="emailKey"/> (the normalized email).</summary>
    public async Task<(Reservation Result, ThrottleConnection Connection)> ReserveAsync(string emailKey, CancellationToken cancellationToken)
    {
        var settings = options.Value.SignIn;
        var now = time.GetUtcNow();
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var reserve = new NpgsqlCommand(Reserve, connection);
            reserve.Parameters.Add(Text(emailKey));
            reserve.Parameters.Add(Time(now));
            reserve.Parameters.Add(new NpgsqlParameter { Value = settings.MaxFailures, NpgsqlDbType = NpgsqlDbType.Integer });
            reserve.Parameters.Add(new NpgsqlParameter { Value = settings.FailureWindow, NpgsqlDbType = NpgsqlDbType.Interval });

            await using (var reader = await reserve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return (new Reservation.Counted(!reader.IsDBNull(0)), new ThrottleConnection(connection, emailKey));
                }
            }

            await using var read = new NpgsqlCommand(ReadLock, connection);
            read.Parameters.Add(Text(emailKey));
            var lockedUntil = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime until
                ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc))
                : now;
            var wait = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((lockedUntil - now).TotalSeconds)));
            return (new Reservation.Locked(wait), new ThrottleConnection(connection, emailKey));
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Clears the email's count, as a success does, on a connection of its own. Used by the reset command.</summary>
    public static async Task ClearAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string emailKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var delete = new NpgsqlCommand("DELETE FROM auth.sign_in_failures WHERE email_key = $1", connection, transaction);
        delete.Parameters.Add(Text(emailKey));
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };
}

/// <summary>The reservation's own connection: a failure writes its audit row here, a success deletes the count here.</summary>
internal sealed class ThrottleConnection(NpgsqlConnection connection, string emailKey) : IAsyncDisposable
{
    public NpgsqlConnection Connection => connection;

    /// <summary>Deletes the count: the attempt was proven good. Also in a dry run.</summary>
    public async Task SucceededAsync(CancellationToken cancellationToken)
    {
        await using var delete = new NpgsqlCommand("DELETE FROM auth.sign_in_failures WHERE email_key = $1", connection);
        delete.Parameters.Add(SignInThrottle.Text(emailKey));
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes one audit row in its own transaction on this connection.</summary>
    public async Task AuditAsync(IAuditWriter audit, AuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audit);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
