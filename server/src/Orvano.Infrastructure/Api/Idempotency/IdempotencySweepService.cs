using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Database;

namespace Orvano.Infrastructure.Api.Idempotency;

/// <summary>
/// Deletes expired rows from <c>core.idempotency_keys</c> every <c>Api:Idempotency:SweepInterval</c>, once the database
/// is ready. A failed run is logged and tried again at the next interval. Feature 10 may move it onto the scheduler.
/// </summary>
internal sealed partial class IdempotencySweepService(
    IdempotencyStore store,
    DatabaseReadiness readiness,
    TimeProvider time,
    IOptions<ApiOptions> options,
    ILogger<IdempotencySweepService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(options.Value.Idempotency.SweepInterval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    internal async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await store.SweepAsync(time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (deleted > 0)
            {
                LogSwept(logger, deleted);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogSweepFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} expired idempotency keys")]
    private static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The idempotency key sweep failed; it runs again at the next interval")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
