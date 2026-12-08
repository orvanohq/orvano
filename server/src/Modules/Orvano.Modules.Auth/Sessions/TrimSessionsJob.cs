using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>The JSON metadata of the Auth module's job payloads.</summary>
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;

/// <summary>The daily trim (spec 0010, AC-18): <c>auth.sessions.trim</c> at 03:30 UTC.</summary>
internal static class AuthJobs
{
    public const string TrimCron = "30 3 * * *";

    public static readonly JobDefinition<NoPayload> TrimSessions = new("auth.sessions.trim", AuthJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// Deletes sessions past their hard limit or idle too long, throttle rows whose window and lock both ended more than a
/// day ago, invitations that expired more than 30 days ago (spec 0011, AC-15), and expired console password reset links
/// (spec 0024, AC-14). Bookkeeping: no event.
/// </summary>
internal sealed partial class TrimSessionsJob(NpgsqlDataSource database, IOptions<AuthOptions> options, AuthMetrics metrics, TimeProvider time, ILogger<TrimSessionsJob> logger) : IJobHandler<NoPayload>
{
    // Each kind with its own idle timeout (spec 0031): $2 for console sessions, $3 for CLI logins.
    private const string TrimSessions = """
        DELETE FROM auth.account_sessions
        WHERE expires_at <= $1
           OR (kind = 'console' AND last_seen_at <= $1 - $2)
           OR (kind = 'cli' AND last_seen_at <= $1 - $3)
        """;

    private const string TrimFailures = """
        DELETE FROM auth.sign_in_failures
        WHERE window_started_at + $2 < $1 - interval '1 day'
          AND (locked_until IS NULL OR locked_until < $1 - interval '1 day')
        """;

    private const string TrimInvitations = "DELETE FROM auth.invitations WHERE expires_at < $1 - interval '30 days'";

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        var settings = options.Value;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        int sessions;
        await using (var command = new NpgsqlCommand(TrimSessions, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = settings.Sessions.IdleTimeout, NpgsqlDbType = NpgsqlDbType.Interval });
            command.Parameters.Add(new NpgsqlParameter { Value = settings.CliSessions.IdleTimeout, NpgsqlDbType = NpgsqlDbType.Interval });
            sessions = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int failures;
        await using (var command = new NpgsqlCommand(TrimFailures, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = settings.SignIn.FailureWindow, NpgsqlDbType = NpgsqlDbType.Interval });
            failures = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int invitations;
        await using (var command = new NpgsqlCommand(TrimInvitations, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            invitations = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int resets = 0, deleted;
        do
        {
            deleted = await AccountReset.AccountResetStore.TrimBatchAsync(connection, now, cancellationToken).ConfigureAwait(false);
            resets += deleted;
        }
        while (deleted == AccountReset.AccountResetStore.TrimBatchSize);

        int cliLogins = 0;
        do
        {
            deleted = await CliLogins.CliLoginStore.TrimBatchAsync(connection, now, cancellationToken).ConfigureAwait(false);
            cliLogins += deleted;
        }
        while (deleted == CliLogins.CliLoginStore.TrimBatchSize);

        metrics.SessionsEnded("expired", sessions);
        LogTrimmed(logger, sessions, failures, invitations, resets, cliLogins);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Sessions} expired console sessions and CLI logins, {Failures} old sign in counters, {Invitations} invitations expired over 30 days ago, {Resets} expired password reset links and {CliLogins} CLI sign in requests expired over a day ago")]
    private static partial void LogTrimmed(ILogger logger, int sessions, int failures, int invitations, int resets, int cliLogins);
}
