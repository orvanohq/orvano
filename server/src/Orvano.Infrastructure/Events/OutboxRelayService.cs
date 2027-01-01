using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.Infrastructure.Events;

/// <summary>
/// Moves committed outbox rows into the ordered log with <c>core.relay_outbox</c> (spec 0008, "The relay"), on the
/// <c>Outbox</c> signal or every <c>Events:PollInterval</c>, and pulses <c>Events</c> when it moved any. The function
/// reads only what is committed, so an event whose transaction commits late is picked up by a later call.
/// </summary>
internal sealed partial class OutboxRelayService(
    NpgsqlDataSource database,
    IPipelineSignals signals,
    DatabaseReadiness readiness,
    TimeProvider time,
    IOptions<EventsOptions> options,
    PipelineMetrics metrics,
    ILogger<OutboxRelayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var seen = signals.Generation(PipelineSignal.Outbox);
                await RelayOnceAsync(stoppingToken).ConfigureAwait(false);
                await signals.WaitAsync(PipelineSignal.Outbox, seen, options.Value.PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping. Rows left in the outbox are moved by the next start.
        }
    }

    /// <summary>Calls the relay function again and again while it returns a full batch. Returns how many rows moved.</summary>
    internal async Task<int> RelayOnceAsync(CancellationToken cancellationToken)
    {
        var batch = options.Value.RelayBatchSize;
        var total = 0;
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            int moved;
            do
            {
                await using var command = new NpgsqlCommand("SELECT core.relay_outbox($1, $2)", connection);
                command.Parameters.Add(new NpgsqlParameter { Value = batch, NpgsqlDbType = NpgsqlDbType.Integer });
                command.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow().ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
                moved = (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
                total += moved;
            }
            while (moved == batch);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRelayFailed(logger, exception);
        }

        if (total > 0)
        {
            metrics.Relayed(total);
            signals.Pulse(PipelineSignal.Events);
        }

        return total;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox relay failed; it runs again after the poll interval")]
    private static partial void LogRelayFailed(ILogger logger, Exception exception);
}
