using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;

namespace Orvano.Infrastructure.Pipeline;

/// <summary>The payload of a job that needs none: <c>{}</c>.</summary>
public sealed record NoPayload
{
    /// <summary>The one value.</summary>
    public static NoPayload Value { get; } = new();
}

/// <summary>The JSON metadata of the pipeline's own payloads.</summary>
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class PipelineJsonContext : JsonSerializerContext;

/// <summary>The two cleanup kinds and their schedules (spec 0008, "Cleanup").</summary>
internal static class PipelineCleanup
{
    public static readonly JobDefinition<NoPayload> TrimEvents = new("events.trim", PipelineJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    public static readonly JobDefinition<NoPayload> TrimDead = new("pipeline.trim_dead", PipelineJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    public const string TrimEventsCron = "*/10 * * * *";

    public const string TrimDeadCron = "17 * * * *";
}

/// <summary>
/// <c>events.trim</c>: deletes events older than <c>Events:Retention</c> that every registered consumer has passed, in
/// batches of 5000, at most 200 per run; then logs an error for each consumer still behind the cutoff.
/// </summary>
internal sealed partial class TrimEventsHandler(
    NpgsqlDataSource database,
    ConsumerRegistry consumers,
    TimeProvider time,
    IOptions<EventsOptions> options,
    ILogger<TrimEventsHandler> logger) : IJobHandler<NoPayload>
{
    internal const int BatchSize = 5000;
    internal const int MaxBatches = 200;

    private const string Behind = """
        SELECT c.consumer, s.last_position - c.position
        FROM core.event_cursors c
        CROSS JOIN core.event_log_state s
        JOIN core.events e ON e.position = c.position + 1
        WHERE s.id AND c.consumer = ANY($1) AND e.recorded_at < $2
        ORDER BY c.consumer
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - options.Value.Retention;
        var names = consumers.Names.ToArray();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        for (var batch = 0; batch < MaxBatches; batch++)
        {
            await using var trim = new NpgsqlCommand("SELECT core.trim_events($1, $2, $3)", connection);
            trim.Parameters.Add(WriterGuard.Time(cutoff));
            trim.Parameters.Add(new NpgsqlParameter { Value = names, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            trim.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
            if ((int)(await trim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0) < BatchSize)
            {
                break;
            }
        }

        await using var behind = new NpgsqlCommand(Behind, connection);
        behind.Parameters.Add(new NpgsqlParameter { Value = names, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        behind.Parameters.Add(WriterGuard.Time(cutoff));
        await using var reader = await behind.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            LogBehind(logger, reader.GetString(0), reader.GetInt64(1));
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The event consumer {Consumer} is {Count} events behind and older than the retention; the log is not trimmed past it")]
    private static partial void LogBehind(ILogger logger, string consumer, long count);
}

/// <summary><c>pipeline.trim_dead</c>: deletes dead jobs and parked events older than their retention, in batches of 1000.</summary>
internal sealed class TrimDeadHandler(
    NpgsqlDataSource database,
    TimeProvider time,
    IOptions<EventsOptions> events,
    IOptions<JobsOptions> jobs) : IJobHandler<NoPayload>
{
    // The condition again outside the batch: a job retried while the delete waited for its row is not dead any more, and stays.
    private const string DeadJobs = """
        DELETE FROM core.jobs WHERE id IN (
          SELECT id FROM core.jobs WHERE state = 'dead' AND dead_at < $1 ORDER BY dead_at LIMIT 1000)
          AND state = 'dead' AND dead_at < $1
        """;

    private const string DeadEvents = """
        DELETE FROM core.dead_events WHERE (consumer, event_id) IN (
          SELECT consumer, event_id FROM core.dead_events WHERE failed_at < $1 ORDER BY failed_at LIMIT 1000)
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await DeleteAllAsync(connection, DeadJobs, now - jobs.Value.DeadRetention, cancellationToken).ConfigureAwait(false);
        await DeleteAllAsync(connection, DeadEvents, now - events.Value.DeadRetention, cancellationToken).ConfigureAwait(false);
    }

    private static async Task DeleteAllAsync(NpgsqlConnection connection, string sql, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        int deleted;
        do
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.Add(WriterGuard.Time(cutoff));
            deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        while (deleted == 1000);
    }
}
