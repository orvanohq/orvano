using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.AgentTokens.Ending;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>The OAuth job kind (spec 0063, AC-21).</summary>
internal static class OAuthJobs
{
    /// <summary>Daily at 04:00 UTC.</summary>
    public const string TrimCron = "0 4 * * *";

    public static readonly JobDefinition<NoPayload> Trim =
        new("ai.oauth.trim", AiJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>ai.oauth.trim</c> (spec 0063, AC-21): requests and codes a day past their expiry (codes project by project under
/// the wall), clients that never got a token past <c>UnusedClientLifetime</c>, and clients idle past
/// <c>KeepIdleClients</c>; a client with a sign in that may still be live is kept. No event (a named outbox exception).
/// </summary>
internal sealed partial class OAuthTrimJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<AiOptions> options,
    TimeProvider time,
    ILogger<OAuthTrimJob> logger) : IJobHandler<NoPayload>
{
    private const string RequestsSql = "DELETE FROM ai.oauth_requests WHERE expires_at < $1";
    private const string CodesSql = "DELETE FROM ai.oauth_codes WHERE expires_at < $1";

    private static readonly string ClientsSql = $"""
        SELECT c.id FROM ai.oauth_clients c
        WHERE ((c.last_used_at IS NULL AND c.created_at < $1) OR coalesce(c.last_used_at, c.created_at) < $2)
          AND {OAuthClients.NoLiveSignIn.Replace("$busy_since", "$3", StringComparison.Ordinal)}
        FOR UPDATE SKIP LOCKED
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var settings = options.Value.OAuth;
        var now = time.GetUtcNow();
        var ended = now.AddDays(-1);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var codes = 0;
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await AiSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            codes += await RunAsync(connection, transaction, CodesSql, cancellationToken, ended).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var requests = await RunAsync(connection, null, RequestsSql, cancellationToken, ended).ConfigureAwait(false);
        var clients = await TrimClientsAsync(connection, now - settings.UnusedClientLifetime, now - settings.KeepIdleClients,
            now - (settings.RequestLifetime + settings.CodeLifetime), cancellationToken).ConfigureAwait(false);
        LogTrimmed(logger, requests, codes, clients);
    }

    // Locks the clients first and looks for a sign in again before the delete, as the cap does. One a sign in holds right
    // now waits for the next run.
    private static async Task<int> TrimClientsAsync(NpgsqlConnection connection, DateTimeOffset unusedBefore, DateTimeOffset idleBefore, DateTimeOffset busySince,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<Guid>();
        await using (var ended = new NpgsqlCommand(ClientsSql, connection, transaction))
        {
            foreach (var value in (DateTimeOffset[])[unusedBefore, idleBefore, busySince])
            {
                ended.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            }

            await using var reader = await ended.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var deleted = ids.Count == 0 ? 0 : await OAuthClients.DeleteLockedAsync(connection, transaction, [.. ids], busySince, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    private static async Task<int> RunAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken,
        params DateTimeOffset[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Requests} OAuth sign in requests, {Codes} codes and {Clients} clients")]
    private static partial void LogTrimmed(ILogger logger, int requests, int codes, int clients);
}
