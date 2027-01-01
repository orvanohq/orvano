using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Usage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Counting;

/// <summary>
/// Writes the pending counts into <c>usage.hours</c> (spec 0084, AC-4) every <c>Usage:FlushInterval</c> and once at
/// shutdown within <see cref="ShutdownFlush"/>: one transaction per project on the app login, with the wall set and the
/// project held (a project gone loses its counts), adding to each hour row with an upsert so several flushes and several
/// processes add up. Counts leave memory before the write and go back when it fails. One flush runs at a time.
/// </summary>
internal sealed partial class UsageFlusher(
    UsageBuffer buffer,
    NpgsqlDataSource database,
    DatabaseReadiness readiness,
    IProjectDirectory projects,
    IOptions<UsageOptions> options,
    UsageMetrics metrics,
    TimeProvider time,
    ILogger<UsageFlusher> logger) : BackgroundService
{
    /// <summary>How long the shutdown flush may take.</summary>
    public static readonly TimeSpan ShutdownFlush = TimeSpan.FromSeconds(5);

    private const string Upsert =
        """
        INSERT INTO usage.hours AS h (project_id, hour, requests, errors, function_runs, function_failures)
        SELECT $1, u.hour, u.requests, u.errors, u.function_runs, u.function_failures
        FROM unnest($2::timestamptz[], $3::bigint[], $4::bigint[], $5::bigint[], $6::bigint[])
             AS u(hour, requests, errors, function_runs, function_failures)
        ON CONFLICT (project_id, hour) DO UPDATE SET
            requests = h.requests + excluded.requests,
            errors = h.errors + excluded.errors,
            function_runs = h.function_runs + excluded.function_runs,
            function_failures = h.function_failures + excluded.function_failures
        """;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!readiness.IsReady)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(ShutdownFlush);
        try
        {
            await FlushNowAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogShutdownFlushCut(logger, buffer.KeyCount);
        }
    }

    /// <summary>Writes everything pending now; for the loop, the shutdown step and tests. Returns the projects written.</summary>
    public async Task<int> FlushNowAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var written = 0;
            var taken = buffer.Take(time.GetUtcNow());
            var groups = taken.GroupBy(pair => pair.Key.ProjectId).ToList();
            for (var i = 0; i < groups.Count; i++)
            {
                var rows = groups[i].ToList();
                try
                {
                    if (await WriteAsync(groups[i].Key, rows, cancellationToken).ConfigureAwait(false))
                    {
                        written++;
                        metrics.Flushed("ok");
                    }
                    else
                    {
                        metrics.Flushed("gone");
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cut short: this project's counts and every one not written yet go back.
                    foreach (var rest in groups.Skip(i).SelectMany(g => g))
                    {
                        buffer.PutBack(rest.Key, rest.Value);
                    }

                    metrics.Flushed("failed");
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Only this project's counts go back; the projects after it are still written,
                    // so one project that keeps failing never holds up the rest.
                    foreach (var row in rows)
                    {
                        buffer.PutBack(row.Key, row.Value);
                    }

                    metrics.Flushed("failed");
                    LogFlushFailed(logger, groups[i].Key, exception.GetType().Name);
                }
            }

            return written;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(options.Value.FlushInterval, time, stoppingToken).ConfigureAwait(false);
                try
                {
                    await FlushNowAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException && (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested))
                {
                    // A failure outside one project's write never stops the host; the next interval tries again.
                    LogLoopFailed(logger, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Returns false when the project no longer exists: its counts are dropped.
    private async Task<bool> WriteAsync(ProjectId projectId, List<KeyValuePair<UsageKey, UsageCounts>> rows, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await UsageSql.ExecuteAsync(connection, transaction, "SET LOCAL statement_timeout = '10s'", cancellationToken).ConfigureAwait(false);
        await UsageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await using (var command = new NpgsqlCommand(Upsert, connection, transaction))
        {
            command.Parameters.Add(UsageSql.Uuid(projectId.Value));
            command.Parameters.Add(UsageSql.Array(rows.Select(r => r.Key.Hour.UtcDateTime).ToArray(), NpgsqlDbType.TimestampTz));
            command.Parameters.Add(UsageSql.Array(rows.Select(r => r.Value.Requests).ToArray(), NpgsqlDbType.Bigint));
            command.Parameters.Add(UsageSql.Array(rows.Select(r => r.Value.Errors).ToArray(), NpgsqlDbType.Bigint));
            command.Parameters.Add(UsageSql.Array(rows.Select(r => r.Value.FunctionRuns).ToArray(), NpgsqlDbType.Bigint));
            command.Parameters.Add(UsageSql.Array(rows.Select(r => r.Value.FunctionFailures).ToArray(), NpgsqlDbType.Bigint));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Never cancel the commit itself: a cancel that lands after the server committed would put back counts
        // already written, and the next flush would add them twice.
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A usage flush failed for project {ProjectId} ({Error}): its counts wait for the next flush")]
    private static partial void LogFlushFailed(ILogger logger, ProjectId projectId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A usage flush round failed ({Error}); the next one tries again")]
    private static partial void LogLoopFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The shutdown usage flush ran out of time with {Count} keys waiting")]
    private static partial void LogShutdownFlushCut(ILogger logger, int count);
}
