using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;

namespace Orvano.Infrastructure.Events;

/// <summary>What one consumer round did.</summary>
internal enum ConsumerRound
{
    /// <summary>A window was handled and the bookmark moved.</summary>
    Handled,

    /// <summary>The handler threw; the failure was recorded.</summary>
    Failed,

    /// <summary>No new events.</summary>
    Idle,

    /// <summary>Another instance holds the bookmark.</summary>
    Locked,

    /// <summary>The next try is not due yet.</summary>
    Waiting,

    /// <summary>The database could not be reached; nothing was counted.</summary>
    DatabaseFailure,
}

/// <summary>
/// Runs every registered consumer (spec 0008, "Consumers"), one loop each, so a failing or slow consumer never delays
/// another. Each round locks the bookmark, reads a window of the log, runs the handler in the bookmark's transaction and
/// moves the bookmark in the same commit. After a failed batch the events of that window go one at a time; an event
/// that fails <c>Events:ConsumerMaxAttempts</c> times is parked in <c>core.dead_events</c> and the consumer moves on.
/// </summary>
internal sealed partial class EventConsumerService(
    NpgsqlDataSource database,
    ConsumerRegistry consumers,
    IServiceScopeFactory scopes,
    IPipelineSignals signals,
    DatabaseReadiness readiness,
    TimeProvider time,
    IOptions<EventsOptions> options,
    PipelineMetrics metrics,
    ILogger<EventConsumerService> logger) : BackgroundService
{
    private const string Ensure = """
        INSERT INTO core.event_cursors (consumer, position, updated_at)
        SELECT $1, last_position, $2 FROM core.event_log_state WHERE id
        ON CONFLICT (consumer) DO NOTHING
        """;

    private const string ReadForJump = """
        SELECT c.position, s.last_position, (SELECT min(position) FROM core.events)
        FROM core.event_cursors c CROSS JOIN core.event_log_state s
        WHERE c.consumer = $1 AND s.id
        FOR UPDATE OF c
        """;

    private const string Lock = """
        SELECT position, single_until, attempts, next_attempt_at FROM core.event_cursors
        WHERE consumer = $1
        FOR UPDATE SKIP LOCKED
        """;

    private const string Advance = """
        UPDATE core.event_cursors
        SET position = $2, attempts = 0, next_attempt_at = NULL, last_error = NULL,
            single_until = CASE WHEN single_until > $2 THEN single_until END, updated_at = $3
        WHERE consumer = $1
        """;

    private const string EnterSingle = """
        UPDATE core.event_cursors SET single_until = GREATEST(single_until, $2), last_error = $3, updated_at = $4 WHERE consumer = $1
        """;

    private const string CountFailure = """
        UPDATE core.event_cursors SET attempts = $2, next_attempt_at = $3, last_error = $4, updated_at = $5 WHERE consumer = $1
        """;

    private const string Park = """
        INSERT INTO core.dead_events (consumer, event_id, position, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, recorded_at, error, attempts, failed_at, call_run_id, call_depth)
        SELECT $1, id, position, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, recorded_at, $3, $4, $5, call_run_id, call_depth
        FROM core.events WHERE position = $2
        ON CONFLICT (consumer, event_id) DO UPDATE SET error = EXCLUDED.error, attempts = EXCLUDED.attempts, failed_at = EXCLUDED.failed_at
        """;

    private readonly ConcurrentDictionary<string, bool> _ensured = new(StringComparer.Ordinal);

    private EventsOptions Settings => options.Value;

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

        await Task.WhenAll(consumers.Names.Select(name => Task.Run(() => LoopAsync(name, stoppingToken), CancellationToken.None))).ConfigureAwait(false);
    }

    private async Task LoopAsync(string name, CancellationToken stoppingToken)
    {
        var poll = Settings.PollInterval;
        var backoff = new LoopBackoff(poll);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var seen = signals.Generation(PipelineSignal.Events);
                var round = await RunConsumerOnceAsync(name, stoppingToken).ConfigureAwait(false);
                if (round != ConsumerRound.DatabaseFailure)
                {
                    backoff.Reset();
                }

                switch (round)
                {
                    case ConsumerRound.Handled:
                    case ConsumerRound.Failed:
                        break;
                    case ConsumerRound.Idle:
                        await signals.WaitAsync(PipelineSignal.Events, seen, poll, stoppingToken).ConfigureAwait(false);
                        break;
                    default:
                        await Task.Delay(poll, stoppingToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // No error ends a consumer's loop: nothing was counted, and the same events come again.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                var wait = backoff.Next();
                LogRoundFailed(logger, exception, name, wait.TotalSeconds);
                try
                {
                    await Task.Delay(wait, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Creates the consumer's bookmark at the head of the log, or moves a stale one past trimmed events.</summary>
    internal async Task EnsureCursorAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();

        await using (var insert = new NpgsqlCommand(Ensure, connection, transaction))
        {
            insert.Parameters.Add(Text(name));
            insert.Parameters.Add(Time(now));
            if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        long position, head;
        long? oldest;
        await using (var read = new NpgsqlCommand(ReadForJump, connection, transaction))
        {
            read.Parameters.Add(Text(name));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            position = reader.GetInt64(0);
            head = reader.GetInt64(1);
            oldest = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        }

        var target = oldest is { } first ? (position < first - 1 ? first - 1 : position) : Math.Max(position, head);
        if (target != position)
        {
            await using var jump = new NpgsqlCommand(Advance, connection, transaction);
            jump.Parameters.Add(Text(name));
            jump.Parameters.Add(Bigint(target));
            jump.Parameters.Add(Time(now));
            await jump.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            LogSkipped(logger, name, target - position);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One round of one consumer (also the test step).</summary>
    internal async Task<ConsumerRound> RunConsumerOnceAsync(string name, CancellationToken cancellationToken)
    {
        if (!consumers.TryGet(name, out var info))
        {
            throw new ArgumentException($"No event consumer is registered with the name '{name}'.", nameof(name));
        }

        NpgsqlConnection? connection = null;
        try
        {
            if (!_ensured.ContainsKey(name))
            {
                await EnsureCursorAsync(name, cancellationToken).ConfigureAwait(false);
                _ensured[name] = true;
            }

            connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await RoundAsync(info, connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDatabaseFailure(exception, connection) && !cancellationToken.IsCancellationRequested)
        {
            LogDatabaseFailure(logger, exception, name);
            return ConsumerRound.DatabaseFailure;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<ConsumerRound> RoundAsync(ConsumerInfo info, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var name = info.Name;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();

        long position;
        long? singleUntil;
        await using (var lockCursor = new NpgsqlCommand(Lock, connection, transaction))
        {
            lockCursor.Parameters.Add(Text(name));
            await using var reader = await lockCursor.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return ConsumerRound.Locked;
            }

            position = reader.GetInt64(0);
            singleUntil = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            if (!reader.IsDBNull(3) && reader.GetFieldValue<DateTimeOffset>(3) > now)
            {
                return ConsumerRound.Waiting;
            }
        }

        var head = await EventRows.HeadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var single = singleUntil is { } until && position < until;
        var upper = Math.Min(head, position + (single ? 1 : Settings.ConsumerBatchSize));
        metrics.Lag(name, head - position);
        if (upper <= position)
        {
            return ConsumerRound.Idle;
        }

        var events = await EventRows.ReadAsync(connection, transaction, position, upper, info.Types, cancellationToken).ConfigureAwait(false);

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var commitSignals = scope.ServiceProvider.GetRequiredService<CommitSignals>();
            var context = new EventConsumerContext(connection, transaction);
            try
            {
                if (events.Count > 0)
                {
                    var consumer = (IEventConsumer)scope.ServiceProvider.GetRequiredService(info.ConsumerType);
                    await consumer.HandleAsync(events, context, cancellationToken).ConfigureAwait(false);
                }

                await using (var advance = new NpgsqlCommand(Advance, connection, transaction))
                {
                    advance.Parameters.Add(Text(name));
                    advance.Parameters.Add(Bigint(upper));
                    advance.Parameters.Add(Time(now));
                    await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsDatabaseFailure(exception, connection) && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                commitSignals.Clear();
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                metrics.HandlerFailed(name);
                await RecordFailureAsync(name, position, upper, single, events, exception, cancellationToken).ConfigureAwait(false);
                return ConsumerRound.Failed;
            }

            commitSignals.Flush();
            context.Committed();
        }

        metrics.Delivered(name, events.Count);
        metrics.Lag(name, head - upper);
        return ConsumerRound.Handled;
    }

    private async Task RecordFailureAsync(string name, long position, long upper, bool single, IReadOnlyList<RecordedEvent> events, Exception exception, CancellationToken cancellationToken)
    {
        var error = JobRunnerService.Describe(exception);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        int attempts;

        // The bookmark must still be where this round read it. Another instance may have failed on the same event since
        // this round's transaction ended, so the tries are counted from the row as it is now.
        await using (var relock = new NpgsqlCommand(Lock, connection, transaction))
        {
            relock.Parameters.Add(Text(name));
            await using var reader = await relock.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetInt64(0) != position)
            {
                return;
            }

            attempts = reader.GetInt32(2);
        }

        if (!single)
        {
            // A batch failed: handle its events one at a time from now on, with nothing counted yet.
            await using var enter = new NpgsqlCommand(EnterSingle, connection, transaction);
            enter.Parameters.Add(Text(name));
            enter.Parameters.Add(Bigint(upper));
            enter.Parameters.Add(Text(error));
            enter.Parameters.Add(Time(now));
            await enter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            LogBatchFailed(logger, exception, name, position + 1, upper);
        }
        else if (attempts + 1 >= Settings.ConsumerMaxAttempts)
        {
            await using (var park = new NpgsqlCommand(Park, connection, transaction))
            {
                park.Parameters.Add(Text(name));
                park.Parameters.Add(Bigint(upper));
                park.Parameters.Add(Text(error));
                park.Parameters.Add(new NpgsqlParameter { Value = attempts + 1, NpgsqlDbType = NpgsqlDbType.Integer });
                park.Parameters.Add(Time(now));
                await park.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var advance = new NpgsqlCommand(Advance, connection, transaction))
            {
                advance.Parameters.Add(Text(name));
                advance.Parameters.Add(Bigint(upper));
                advance.Parameters.Add(Time(now));
                await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var parked = events[0].Event;
            metrics.Parked(name);
            LogParked(logger, name, parked.Id.ToString(), parked.Type, upper, attempts + 1, error);
        }
        else
        {
            var tries = attempts + 1;
            await using var count = new NpgsqlCommand(CountFailure, connection, transaction);
            count.Parameters.Add(Text(name));
            count.Parameters.Add(new NpgsqlParameter { Value = tries, NpgsqlDbType = NpgsqlDbType.Integer });
            count.Parameters.Add(Time(now + RetryWait(tries)));
            count.Parameters.Add(Text(error));
            count.Parameters.Add(Time(now));
            await count.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            LogEventFailed(logger, exception, name, upper, tries);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The wait before try <c>n + 1</c> after <c>n</c> failed tries of one event: <c>5^(n-1)</c> seconds.</summary>
    internal static TimeSpan RetryWait(int failedTries) => TimeSpan.FromSeconds(Math.Pow(5, Math.Max(0, failedTries - 1)));

    /// <summary>A transient Npgsql error, or a connection that is no longer open after the throw.</summary>
    internal static bool IsDatabaseFailure(Exception exception, NpgsqlConnection? connection) =>
        exception is NpgsqlException { IsTransient: true }
        || (connection is not null && connection.State != System.Data.ConnectionState.Open && exception is NpgsqlException or System.IO.IOException or TimeoutException)
        || (connection is null && exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException);

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Bigint(long value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bigint };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The event consumer {Consumer} was behind the trimmed log; its bookmark skipped {Count} events")]
    private static partial void LogSkipped(ILogger logger, string consumer, long count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The event consumer {Consumer} failed on the events at positions {First} to {Last}; it handles them one at a time now")]
    private static partial void LogBatchFailed(ILogger logger, Exception exception, string consumer, long first, long last);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The event consumer {Consumer} failed on the event at position {Position}, try {Attempts}; it tries again later")]
    private static partial void LogEventFailed(ILogger logger, Exception exception, string consumer, long position, int attempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "The event consumer {Consumer} parked the event {EventId} of type {Type} at position {Position} after {Attempts} tries: {Error}")]
    private static partial void LogParked(ILogger logger, string consumer, string eventId, string type, long position, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The event consumer {Consumer} could not reach the database; nothing was counted")]
    private static partial void LogDatabaseFailure(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(Level = LogLevel.Error, Message = "A round of the event consumer {Consumer} failed outside its handler; nothing was counted and it tries again in {Seconds} seconds")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception, string consumer, double seconds);
}
