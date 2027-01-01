using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Scheduling;

namespace Orvano.Infrastructure.Pipeline;

/// <summary>
/// The one hosted service of the pipeline: starts the relay, the consumers, the job runner and the scheduler, and stops
/// them together. Each of them handles the errors of its own rounds; an error that still ends one is logged and that
/// service starts again after a <see cref="LoopBackoff"/> wait, because a stopped worker must neither go unnoticed nor take
/// the API down with it (spec 0008, "Errors in a loop"). A test host removes it to drive each step by hand.
/// </summary>
internal sealed partial class PipelineHost(
    OutboxRelayService relay,
    EventConsumerService consumers,
    JobRunnerService jobs,
    SchedulerService scheduler,
    ILogger<PipelineHost> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private Task[] _watches = [];

    private BackgroundService[] Services => [relay, consumers, jobs, scheduler];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var service in Services)
        {
            await service.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        _watches = [.. Services.Select(WatchAsync)];
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(Services.Select(service => service.StopAsync(cancellationToken))).ConfigureAwait(false);
        await Task.WhenAny(Task.WhenAll(_watches), Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels and never disposes the token source, as <see cref="BackgroundService"/> does: two callers can stop one host
    /// at once, and the first to finish disposes it while the other still stops. The source has no timer and no link, so
    /// there is nothing to free.
    /// </summary>
    public void Dispose() => _stopping.Cancel();

    private async Task WatchAsync(BackgroundService service)
    {
        var stopping = _stopping.Token;
        var backoff = new LoopBackoff(TimeSpan.FromSeconds(1));
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await (service.ExecuteTask ?? Task.CompletedTask).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // Whatever ended the service, it is logged and the service starts again.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                if (stopping.IsCancellationRequested)
                {
                    return;
                }

                if (Stopwatch.GetElapsedTime(started) > LoopBackoff.Max)
                {
                    backoff.Reset();
                }

                var wait = backoff.Next();
                LogServiceEnded(logger, exception, service.GetType().Name, wait.TotalSeconds);
                try
                {
                    await Task.Delay(wait, stopping).ConfigureAwait(false);

                    // Linked to the stop, so a service started while the host stops ends at once.
                    await service.StartAsync(stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The pipeline service {Service} ended on an error; it starts again in {Seconds} seconds")]
    private static partial void LogServiceEnded(ILogger logger, Exception exception, string service, double seconds);
}
