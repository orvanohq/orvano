using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.OAuth;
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
/// more than a day ago (each project's own lock window, spec 0026) and that hold no lock, spec 0021 the expired sign in
/// tokens, spec 0022 the expired OAuth flows and spec 0025 the used ID tokens past their expiry. Bookkeeping: no event
/// (a named exception).
/// </summary>
internal sealed partial class TrimUserSessionsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    Security.SecuritySettingsCache security,
    IOptions<AuthOptions> options,
    TimeProvider time,
    ILogger<TrimUserSessionsJob> logger) : IJobHandler<NoPayload>
{
    public const int BatchSize = 10_000;

    // Each statement repeats its condition outside the batch's SELECT: a row another transaction renewed while the delete
    // waited for it is checked again on its new values, and stays.
    private const string Trim = """
        DELETE FROM auth.user_sessions WHERE id IN (
          SELECT id FROM auth.user_sessions WHERE project_id = $1 AND (expires_at <= $2 OR last_refreshed_at <= $2 - $3) LIMIT $4)
          AND (expires_at <= $2 OR last_refreshed_at <= $2 - $3)
        """;

    // Spec 0018, AC-18: a failure count whose window ended more than a day ago and that holds no lock.
    private const string TrimFailures = """
        DELETE FROM auth.user_sign_in_failures WHERE (project_id, email_key) IN (
          SELECT project_id, email_key FROM auth.user_sign_in_failures
          WHERE project_id = $1 AND window_started_at <= $2 - $3 - interval '1 day' AND (locked_until IS NULL OR locked_until <= $2) LIMIT $4)
          AND window_started_at <= $2 - $3 - interval '1 day' AND (locked_until IS NULL OR locked_until <= $2)
        """;

    // Spec 0021, AC-13: sign in tokens past their expiry ($3 is zero).
    private const string TrimSignInTokens = """
        DELETE FROM auth.sign_in_tokens WHERE (project_id, email_normalized, kind) IN (
          SELECT project_id, email_normalized, kind FROM auth.sign_in_tokens WHERE project_id = $1 AND expires_at <= $2 - $3 LIMIT $4)
          AND expires_at <= $2 - $3
        """;

    // Spec 0022: OAuth flows past their expiry, started or authorized ($3 is zero).
    private const string TrimOAuthFlows = """
        DELETE FROM auth.oauth_flows WHERE state_hash IN (
          SELECT state_hash FROM auth.oauth_flows WHERE project_id = $1 AND expires_at <= $2 - $3 LIMIT $4)
          AND expires_at <= $2 - $3
        """;

    // Spec 0025, AC-3: used ID tokens past their exp, kept one more minute ($3) so a token the clock skew still accepts
    // stays refused.
    private const string TrimUsedIdTokens = """
        DELETE FROM auth.used_id_tokens WHERE (project_id, token_hash) IN (
          SELECT project_id, token_hash FROM auth.used_id_tokens WHERE project_id = $1 AND expires_at <= $2 - $3 LIMIT $4)
          AND expires_at <= $2 - $3
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        var idle = options.Value.UserSessions.IdleTimeout;
        var trimmed = 0;
        var failures = 0;
        var tokens = 0;
        var flows = 0;
        var idTokens = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            trimmed += await TrimAsync(connection, Trim, project.Id, now, idle, cancellationToken).ConfigureAwait(false);
            var window = (await security.GetAsync(project.Id, cancellationToken).ConfigureAwait(false)).SignInLock.Window;
            failures += await TrimAsync(connection, TrimFailures, project.Id, now, window, cancellationToken).ConfigureAwait(false);
            tokens += await TrimAsync(connection, TrimSignInTokens, project.Id, now, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            flows += await TrimAsync(connection, TrimOAuthFlows, project.Id, now, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            idTokens += await TrimAsync(connection, TrimUsedIdTokens, project.Id, now, IdTokenCheck.ClockSkew, cancellationToken).ConfigureAwait(false);
        }

        LogTrimmed(logger, trimmed, failures, tokens, flows, idTokens);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} expired user sessions, {Failures} old sign in failure counts, {Tokens} expired sign in tokens, {Flows} expired OAuth flows and {IdTokens} expired used ID tokens")]
    private static partial void LogTrimmed(ILogger logger, int count, int failures, int tokens, int flows, int idTokens);
}
