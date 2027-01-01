using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Persistence;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Writing;

/// <summary>
/// The one background writer per process (spec 0065, AC-8): drains <see cref="TenantLogBuffer"/> and flushes when it
/// holds <c>Logs:Writer:BatchSize</c> entries or <c>Logs:Writer:FlushInterval</c> after the oldest waiting entry. One
/// flush is one transaction on the app login: per project a savepoint, the wall, and one <c>INSERT ... SELECT FROM
/// unnest(...)</c> with one array parameter per column. A project whose insert fails with a data or constraint error loses
/// only its own entries; a flush that fails as a whole drops its batch and waits <c>Logs:Writer:FailureBackoff</c>. At
/// shutdown it ends the flush in flight and flushes what it holds within <see cref="ShutdownFlush"/>.
/// </summary>
internal sealed partial class TenantLogWriter(
    TenantLogBuffer buffer,
    NpgsqlDataSource database,
    DatabaseReadiness readiness,
    LogPartitions partitions,
    IOptions<LogsOptions> options,
    LogsMetrics metrics,
    TimeProvider time,
    ILogger<TenantLogWriter> logger) : BackgroundService
{
    /// <summary>How long the shutdown flush may take.</summary>
    public static readonly TimeSpan ShutdownFlush = TimeSpan.FromSeconds(5);

    private const string Insert =
        """
        INSERT INTO logs.entries (project_id, at, service, level, request_id, message, fields, method, route, operation, status, duration_ms,
                                  error_code, actor_type, actor_id, function_id, run_id, stream, outcome)
        SELECT $1, u.at, u.service, u.level, u.request_id, u.message, u.fields::jsonb, u.method, u.route, u.operation, u.status, u.duration_ms,
               u.error_code, u.actor_type, u.actor_id, u.function_id, u.run_id, u.stream, u.outcome
        FROM unnest($2::timestamptz[], $3::text[], $4::text[], $5::uuid[], $6::text[], $7::text[], $8::text[], $9::text[], $10::text[],
                    $11::smallint[], $12::integer[], $13::text[], $14::text[], $15::uuid[], $16::uuid[], $17::uuid[], $18::text[], $19::text[])
             AS u(at, service, level, request_id, message, fields, method, route, operation, status, duration_ms, error_code, actor_type,
                  actor_id, function_id, run_id, stream, outcome)
        """;

    private readonly SemaphoreSlim _flushGate = new(1, 1);

    // What a flush runs on: a stop cancels it ShutdownFlush later, never at once, so the batch in flight is still stored.
    // Not disposed, like the base class's own source, because a host may stop a service it has disposed.
    private readonly CancellationTokenSource _flushing = new();

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _flushing.CancelAfter(ShutdownFlush);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!readiness.IsReady)
        {
            return;
        }

        try
        {
            buffer.OfferNotices();
            await FlushNowAsync(_flushing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogShutdownFlushCut(logger, buffer.Depth);
        }
    }

    /// <summary>Drains everything waiting now, in batches; for the shutdown step and tests. Returns the entries stored.</summary>
    public async Task<int> FlushNowAsync(CancellationToken cancellationToken)
    {
        var stored = 0;
        while (true)
        {
            var batch = Take(options.Value.Writer.BatchSize);
            if (batch.Count == 0)
            {
                return stored;
            }

            stored += await FlushAsync(batch, cancellationToken).ConfigureAwait(false);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var reader = buffer.Reader;
        Task<bool>? waiting = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settings = options.Value.Writer;
                buffer.OfferNotices();
                if (reader.Count == 0)
                {
                    // One wait at a time: the channel keeps every wait until the next entry, so one that outlasts the
                    // interval is waited on again.
                    if (waiting is null or { IsCompleted: true })
                    {
                        waiting = reader.WaitToReadAsync(stoppingToken).AsTask();
                    }

                    await WaitAsync(waiting, settings.FlushInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // The oldest waiting entry is here now: wait at most the interval for a full batch.
                var deadline = time.GetUtcNow() + settings.FlushInterval;
                while (reader.Count < settings.BatchSize && time.GetUtcNow() < deadline && !stoppingToken.IsCancellationRequested)
                {
                    await WaitAsync(Task.Delay(TimeSpan.FromMilliseconds(50), time, stoppingToken), deadline - time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                }

                var batch = Take(settings.BatchSize);
                if (batch.Count > 0 && await FlushAsync(batch, _flushing.Token).ConfigureAwait(false) < 0)
                {
                    await Task.Delay(settings.FailureBackoff, time, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private List<TenantLogEntry> Take(int max)
    {
        var batch = new List<TenantLogEntry>(Math.Min(max, Math.Max(1, buffer.Depth)));
        while (batch.Count < max && buffer.Reader.TryRead(out var entry))
        {
            batch.Add(entry);
        }

        return batch;
    }

    private async Task WaitAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    // Returns the entries stored, or -1 when the flush failed as a whole.
    private async Task<int> FlushAsync(List<TenantLogEntry> batch, CancellationToken cancellationToken)
    {
        // What a failure from here on loses.
        var unwritten = Accept(batch);
        var entered = false;
        try
        {
            await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            var started = Stopwatch.GetTimestamp();
            var (stored, missing) = await WriteAsync(unwritten, cancellationToken).ConfigureAwait(false);
            unwritten = missing;
            if (missing.Count > 0)
            {
                // A day with no partition (AC-10): ensure the partitions once and retry those entries once.
                await partitions.EnsureAsync(cancellationToken).ConfigureAwait(false);
                var (again, stillMissing) = await WriteAsync(missing, cancellationToken).ConfigureAwait(false);
                stored += again;
                Drop(stillMissing, DropReasons.WriteFailed);
            }

            metrics.Flushed(Stopwatch.GetElapsedTime(started));
            return stored;
        }
        catch (Exception exception)
        {
            Drop(unwritten, DropReasons.WriteFailed);
            foreach (var group in unwritten.GroupBy(e => e.ProjectId))
            {
                LogFlushFailed(logger, group.Key, group.Count(), exception.GetType().Name);
            }

            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return -1;
        }
        finally
        {
            if (entered)
            {
                _flushGate.Release();
            }
        }
    }

    // AC-8: an entry outside [start of yesterday, end of the day after tomorrow] (UTC) is dropped before the insert.
    private List<TenantLogEntry> Accept(List<TenantLogEntry> batch)
    {
        var today = new DateTimeOffset(time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var (from, until) = (today.AddDays(-1), today.AddDays(3));
        var accepted = new List<TenantLogEntry>(batch.Count);
        foreach (var entry in batch)
        {
            if (entry.At >= from && entry.At < until)
            {
                accepted.Add(EntryRedaction.Apply(entry));
            }
            else
            {
                metrics.Dropped(entry.Service, DropReasons.WriteFailed);
            }
        }

        return accepted;
    }

    private async Task<(int Stored, List<TenantLogEntry> Missing)> WriteAsync(List<TenantLogEntry> entries, CancellationToken cancellationToken)
    {
        var missing = new List<TenantLogEntry>();
        if (entries.Count == 0)
        {
            return (0, missing);
        }

        var stored = new List<TenantLogEntry>(entries.Count);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LogsSql.ExecuteAsync(connection, transaction, "SET LOCAL statement_timeout = '10s'", cancellationToken).ConfigureAwait(false);
        foreach (var group in entries.GroupBy(e => e.ProjectId))
        {
            var rows = group.ToList();
            await transaction.SaveAsync("project", cancellationToken).ConfigureAwait(false);
            try
            {
                await LogsSql.UseProjectAsync(connection, transaction, group.Key, cancellationToken).ConfigureAwait(false);
                await InsertAsync(connection, transaction, group.Key, rows, cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseAsync("project", cancellationToken).ConfigureAwait(false);
                stored.AddRange(rows);
            }
            catch (PostgresException exception) when (exception.SqlState.StartsWith("22", StringComparison.Ordinal) || exception.SqlState.StartsWith("23", StringComparison.Ordinal))
            {
                await transaction.RollbackAsync("project", cancellationToken).ConfigureAwait(false);
                if (exception.SqlState == PostgresErrorCodes.CheckViolation && exception.ConstraintName is null)
                {
                    // No partition holds the row's day (23514 with no constraint name).
                    missing.AddRange(rows);
                }
                else
                {
                    Drop(rows, DropReasons.WriteFailed);
                    LogProjectFailed(logger, group.Key, rows.Count, exception.SqlState);
                }
            }
        }

        // Not canceled: a commit cut short could have gone through, and its entries would count as lost.
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var service in stored.GroupBy(e => e.Service))
        {
            metrics.Written(service.Key, service.Count());
        }

        return (stored.Count, missing);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, List<TenantLogEntry> rows,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Insert, connection, transaction);
        command.Parameters.Add(LogsSql.Uuid(projectId.Value));
        command.Parameters.Add(Column(rows.Select(e => e.At.UtcDateTime).ToArray(), NpgsqlDbType.TimestampTz));
        command.Parameters.Add(Column(rows.Select(e => LogsMetrics.ServiceName(e.Service)).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => LogsMetrics.LevelName(e.Level)).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.RequestId?.Value).ToArray(), NpgsqlDbType.Uuid));
        command.Parameters.Add(Column(rows.Select(e => e.Message).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.FieldsJson).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.Method).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.Route).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.Operation).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.Status is { } s ? (short?)Math.Clamp(s, short.MinValue, short.MaxValue) : null).ToArray(), NpgsqlDbType.Smallint));
        command.Parameters.Add(Column(rows.Select(e => e.DurationMs is { } d ? (int?)Math.Clamp(d, 0, int.MaxValue) : null).ToArray(), NpgsqlDbType.Integer));
        command.Parameters.Add(Column(rows.Select(e => e.ErrorCode).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.ActorType?.ToName()).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.ActorId).ToArray(), NpgsqlDbType.Uuid));
        command.Parameters.Add(Column(rows.Select(e => e.FunctionId?.Value).ToArray(), NpgsqlDbType.Uuid));
        command.Parameters.Add(Column(rows.Select(e => e.RunId?.Value).ToArray(), NpgsqlDbType.Uuid));
        command.Parameters.Add(Column(rows.Select(e => e.Stream).ToArray(), NpgsqlDbType.Text));
        command.Parameters.Add(Column(rows.Select(e => e.Outcome).ToArray(), NpgsqlDbType.Text));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // One array parameter per column, so the parameter count never grows with the batch.
    private static NpgsqlParameter Column<T>(T[] values, NpgsqlDbType type) => new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | type };

    private void Drop(IEnumerable<TenantLogEntry> entries, string reason)
    {
        foreach (var entry in entries)
        {
            metrics.Dropped(entry.Service, reason);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A tenant log flush failed ({Error}): dropped {Count} entries of project {ProjectId}")]
    private static partial void LogFlushFailed(ILogger logger, ProjectId projectId, int count, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Count} tenant log entries of project {ProjectId}: the insert failed with {SqlState}")]
    private static partial void LogProjectFailed(ILogger logger, ProjectId projectId, int count, string sqlState);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The shutdown flush ran out of time with {Count} tenant log entries waiting")]
    private static partial void LogShutdownFlushCut(ILogger logger, int count);
}
