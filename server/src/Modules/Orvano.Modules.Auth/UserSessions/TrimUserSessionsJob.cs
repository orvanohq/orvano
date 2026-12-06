using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;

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
/// project under each wall, in batches of 10,000. Bookkeeping: no event (a named exception).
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

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        var idle = options.Value.UserSessions.IdleTimeout;
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            int deleted;
            do
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await SigningKeyJobs.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                await using (var command = new NpgsqlCommand(Trim, connection, transaction))
                {
                    command.Parameters.Add(SigningKeyJobs.Uuid(project.Id.Value));
                    command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                    command.Parameters.Add(new NpgsqlParameter { Value = idle, NpgsqlDbType = NpgsqlDbType.Interval });
                    command.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
                    deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                trimmed += deleted;
            }
            while (deleted == BatchSize);
        }

        LogTrimmed(logger, trimmed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} expired user sessions")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
