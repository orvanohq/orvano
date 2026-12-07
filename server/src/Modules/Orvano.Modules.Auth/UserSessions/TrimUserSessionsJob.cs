using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>The user session and signing key trims of spec 0016.</summary>
internal static class UserSessionJobs
{
    /// <summary>Daily at 03:40 UTC.</summary>
    public const string TrimUserSessionsCron = "40 3 * * *";

    /// <summary>Hourly, at minute 7.</summary>
    public const string TrimSigningKeysCron = "7 * * * *";

    public static readonly JobDefinition<NoPayload> TrimUserSessions = new("auth.user_sessions.trim", AuthJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    public static readonly JobDefinition<NoPayload> TrimSigningKeys = new("auth.signing_keys.trim", AuthJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>auth.user_sessions.trim</c> (spec 0016, AC-19): deletes sessions past their idle or absolute limit, project by
/// project under each wall, in batches of 10,000. Spec 0018 adds the end user sign in failure counts whose window ended
/// more than a day ago and that hold no lock, and spec 0021 the expired sign in tokens. Bookkeeping: no event (a named exception).
/// </summary>
internal sealed partial class TrimUserSessionsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<AuthOptions> options,
    TimeProvider time,
    ILogger<TrimUserSessionsJob> logger) : IJobHandler<NoPayload>
{
    public const int BatchSize = 10_000;

    private const string Trim = """
        DELETE FROM auth.user_sessions WHERE id IN (
          SELECT id FROM auth.user_sessions WHERE project_id = $1 AND (expires_at <= $2 OR last_refreshed_at <= $2 - $3) LIMIT $4)
        """;

    // Spec 0018, AC-18: a failure count whose window ended more than a day ago and that holds no lock.
    private const string TrimFailures = """
        DELETE FROM auth.user_sign_in_failures WHERE (project_id, email_key) IN (
          SELECT project_id, email_key FROM auth.user_sign_in_failures
          WHERE project_id = $1 AND window_started_at <= $2 - $3 - interval '1 day' AND (locked_until IS NULL OR locked_until <= $2) LIMIT $4)
        """;

    // Spec 0021, AC-13: sign in tokens past their expiry ($3 is zero).
    private const string TrimSignInTokens = """
        DELETE FROM auth.sign_in_tokens WHERE (project_id, email_normalized, kind) IN (
          SELECT project_id, email_normalized, kind FROM auth.sign_in_tokens WHERE project_id = $1 AND expires_at <= $2 - $3 LIMIT $4)
        """;

    // Spec 0022: OAuth flows past their expiry, started or authorized ($3 is zero).
    private const string TrimOAuthFlows = """
        DELETE FROM auth.oauth_flows WHERE state_hash IN (
          SELECT state_hash FROM auth.oauth_flows WHERE project_id = $1 AND expires_at <= $2 - $3 LIMIT $4)
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        var idle = options.Value.UserSessions.IdleTimeout;
        var window = options.Value.SignIn.FailureWindow;
        var trimmed = 0;
        var failures = 0;
        var tokens = 0;
        var flows = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            trimmed += await TrimAsync(connection, Trim, project.Id, now, idle, cancellationToken).ConfigureAwait(false);
            failures += await TrimAsync(connection, TrimFailures, project.Id, now, window, cancellationToken).ConfigureAwait(false);
            tokens += await TrimAsync(connection, TrimSignInTokens, project.Id, now, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            flows += await TrimAsync(connection, TrimOAuthFlows, project.Id, now, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        }

        LogTrimmed(logger, trimmed, failures, tokens, flows);
    }

    // Runs one trim statement in batches, each in its own transaction under the project's wall.
    private static async Task<int> TrimAsync(NpgsqlConnection connection, string statement, ProjectId projectId, DateTimeOffset now, TimeSpan span, CancellationToken cancellationToken)
    {
        var total = 0;
        int deleted;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand(statement, connection, transaction))
            {
                command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
                command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                command.Parameters.Add(new NpgsqlParameter { Value = span, NpgsqlDbType = NpgsqlDbType.Interval });
                command.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
                deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == BatchSize);
        return total;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} expired user sessions, {Failures} old sign in failure counts, {Tokens} expired sign in tokens and {Flows} expired OAuth flows")]
    private static partial void LogTrimmed(ILogger logger, int count, int failures, int tokens, int flows);
}
