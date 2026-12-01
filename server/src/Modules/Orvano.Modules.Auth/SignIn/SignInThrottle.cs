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
/// for one window from that attempt. A success deletes the row.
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

    /// <summary>The longest key the throttle stores as typed; a longer one is stored as its SHA-256.</summary>
    public const int MaxKeyLength = 254;

    /// <summary>
    /// The throttle key of a typed email: the normalized email, or, for a value longer than any valid email, a fixed
    /// length hash of it, so a huge value can neither overflow the key's index nor fill the table with large rows.
    /// </summary>
    public static string KeyFor(string? typedEmail)
    {
        var normalized = Domain.AccountEmail.Normalize(typedEmail);
        return normalized.Length <= MaxKeyLength
            ? normalized
            : "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)));
    }

    /// <summary>
    /// Counts one attempt for <paramref name="emailKey"/> (from <see cref="KeyFor"/>) on a connection of its own, which
    /// goes back to the pool at once: nothing holds a connection while the request waits for a hashing slot.
    /// </summary>
    public async Task<(Reservation Result, ThrottleTicket Ticket)> ReserveAsync(string emailKey, CancellationToken cancellationToken)
    {
        var settings = options.Value.SignIn;
        var now = time.GetUtcNow();
        var ticket = new ThrottleTicket(database, emailKey);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var reserve = new NpgsqlCommand(Reserve, connection);
        reserve.Parameters.Add(Text(emailKey));
        reserve.Parameters.Add(Time(now));
        reserve.Parameters.Add(new NpgsqlParameter { Value = settings.MaxFailures, NpgsqlDbType = NpgsqlDbType.Integer });
        reserve.Parameters.Add(new NpgsqlParameter { Value = settings.FailureWindow, NpgsqlDbType = NpgsqlDbType.Interval });

        await using (var reader = await reserve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (new Reservation.Counted(!reader.IsDBNull(0)), ticket);
            }
        }

        await using var read = new NpgsqlCommand(ReadLock, connection);
        read.Parameters.Add(Text(emailKey));
        var lockedUntil = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime until
            ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc))
            : now;
        var wait = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((lockedUntil - now).TotalSeconds)));
        return (new Reservation.Locked(wait), ticket);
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

/// <summary>
/// What a sign in does after its reservation, each step on a connection of its own, opened only when needed: a success
/// deletes the count, a failure writes its audit row, or, for an email no account has, an equal empty commit.
/// </summary>
internal sealed class ThrottleTicket(NpgsqlDataSource database, string emailKey)
{
    /// <summary>Deletes the count: the attempt was proven good. Also in a dry run.</summary>
    public async Task SucceededAsync(CancellationToken cancellationToken)
    {
        await using var delete = database.CreateCommand("DELETE FROM auth.sign_in_failures WHERE email_key = $1");
        delete.Parameters.Add(SignInThrottle.Text(emailKey));
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes one audit row in its own transaction.</summary>
    public async Task AuditAsync(IAuditWriter audit, AuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audit);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The failure of an email no account has: a transaction that takes a transaction ID and commits, so it waits for
    /// a WAL flush like the audit row of a known email does, and the two failures cost the same (review 2026-12-01).
    /// </summary>
    public async Task MatchAuditCostAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var take = new NpgsqlCommand("SELECT pg_current_xact_id()", connection, transaction))
        {
            await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
