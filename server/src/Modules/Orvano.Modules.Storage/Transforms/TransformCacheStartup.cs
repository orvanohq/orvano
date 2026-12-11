using Microsoft.Extensions.Hosting;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>
/// Starts the transform cache in the background (spec 0049, AC-10): makes its folders, deletes every temporary file and
/// counts the results already there. Requests are served meanwhile; no trim runs until the scan ends.
/// </summary>
internal sealed class TransformCacheStartup(TransformCache cache, StorageMetrics metrics) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        metrics.ObserveCache(() => cache.TotalBytes);
        return Task.Run(cache.Start, stoppingToken);
    }
}
