using Microsoft.Extensions.Hosting;

namespace Orvano.Modules.Realtime.Dispatch;

/// <summary>
/// Runs the <see cref="RealtimeDispatcher"/> loop in the host and closes every connection on a clean stop. Test hosts
/// leave it out unless the pipeline runs, and step the dispatcher themselves.
/// </summary>
internal sealed class RealtimeDispatcherService(RealtimeDispatcher dispatcher) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => dispatcher.RunAsync(stoppingToken);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        dispatcher.CloseForStop();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
