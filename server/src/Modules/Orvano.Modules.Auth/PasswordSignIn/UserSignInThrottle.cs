using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.SignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// The end user failure lock (spec 0018, "Throttle"): spec 0010's sign in throttle keyed by the project and the
/// email. Every sign in attempt and every password change is counted before any hash, in one atomic upsert under the
/// project's wall on a connection of its own, committed at once (bookkeeping: no event, also in a dry run). The
/// attempt that reaches the project's <c>sign_in_lock</c> (spec 0026; by default <c>Auth:SignIn:MaxFailures</c> within
/// <c>Auth:SignIn:FailureWindow</c>) locks the email in the project for one window from that attempt. A success, or a completed reset, clears the count after its commit.
/// </summary>
internal sealed partial class UserSignInThrottle(
    NpgsqlDataSource database,
    Security.SecuritySettingsCache security,
    TimeProvider time,
    ILogger<UserSignInThrottle> logger)
{
    // As spec 0010's statement: the WHERE on DO UPDATE leaves a locked row alone and returns no row, so "locked before"
    // is decided atomically under the row lock, and a window that started a full window ago starts over.
    private const string Reserve = """
        INSERT INTO auth.user_sign_in_failures AS f (project_id, email_key, failures, window_started_at, locked_until)
        VALUES ($5, $1, 1, $2, CASE WHEN $3 <= 1 THEN $2 + $4 END)
        ON CONFLICT (project_id, email_key) DO UPDATE SET
          failures = CASE WHEN f.window_started_at <= $2 - $4 THEN 1 ELSE f.failures + 1 END,
          window_started_at = CASE WHEN f.window_started_at <= $2 - $4 THEN $2 ELSE f.window_started_at END,
          locked_until = CASE WHEN (CASE WHEN f.window_started_at <= $2 - $4 THEN 1 ELSE f.failures + 1 END) >= $3 THEN $2 + $4 END
        WHERE f.locked_until IS NULL OR f.locked_until <= $2
        RETURNING locked_until
        """;

    private const string ReadLock = "SELECT locked_until FROM auth.user_sign_in_failures WHERE project_id = $2 AND email_key = $1";

    private const string Clear = "DELETE FROM auth.user_sign_in_failures WHERE project_id = $2 AND email_key = $1";

    /// <summary>The throttle key of a typed or stored email: spec 0010's <see cref="SignInThrottle.KeyFor"/>.</summary>
    public static string KeyFor(string? email) => SignInThrottle.KeyFor(email);

    /// <summary>Spec 0027: deletes the email's count in the caller's transaction (an email change or a user delete).</summary>
    public static async Task DeleteInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string emailKey, CancellationToken cancellationToken)
    {
        await using var delete = new NpgsqlCommand(Clear, connection, transaction);
        delete.Parameters.Add(SignInThrottle.Text(emailKey));
        delete.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Counts one attempt for the email in the project. Nothing holds the connection while the request hashes.</summary>
    public async Task<Reservation> ReserveAsync(ProjectId projectId, string emailKey, CancellationToken cancellationToken)
    {
        var settings = (await security.GetAsync(projectId, cancellationToken).ConfigureAwait(false)).SignInLock;
        var now = time.GetUtcNow().ToUniversalTime();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

        Reservation? counted = null;
        await using (var reserve = new NpgsqlCommand(Reserve, connection, transaction))
        {
            reserve.Parameters.Add(SignInThrottle.Text(emailKey));
            reserve.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            reserve.Parameters.Add(new NpgsqlParameter { Value = settings.Max, NpgsqlDbType = NpgsqlDbType.Integer });
            reserve.Parameters.Add(new NpgsqlParameter { Value = settings.Window, NpgsqlDbType = NpgsqlDbType.Interval });
            reserve.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            await using var reader = await reserve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                counted = new Reservation.Counted(!reader.IsDBNull(0));
            }
        }

        if (counted is null)
        {
            await using var read = new NpgsqlCommand(ReadLock, connection, transaction);
            read.Parameters.Add(SignInThrottle.Text(emailKey));
            read.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            var lockedUntil = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime until
                ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc))
                : now;
            counted = new Reservation.Locked(TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((lockedUntil - now).TotalSeconds))));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return counted;
    }

    /// <summary>
    /// Clears the email's count after a success committed, on a connection of its own. A failure here is logged and
    /// ignored: the change already committed, and the count runs out with its window.
    /// </summary>
    public async Task ClearAsync(ProjectId projectId, string emailKey, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var delete = new NpgsqlCommand(Clear, connection, transaction))
            {
                delete.Parameters.Add(SignInThrottle.Text(emailKey));
                delete.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            LogClearFailed(logger, projectId, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sign in failure count of an email in the project {ProjectId} could not be cleared; it runs out with its window")]
    private static partial void LogClearFailed(ILogger logger, ProjectId projectId, Exception exception);
}
