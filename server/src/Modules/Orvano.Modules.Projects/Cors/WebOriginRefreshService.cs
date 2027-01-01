using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Projects.Cors;

/// <summary>
/// Keeps this process's <see cref="WebOriginSnapshot"/> current (spec 0012): the first load once the database is
/// ready, then a reload every <c>Projects:OriginsRefreshInterval</c>, so a platform changed by another process reaches
/// this one in time. A failed load is a warning; the copy stays as it was.
/// </summary>
internal sealed class WebOriginRefreshService(
    WebOriginSnapshot origins,
    DatabaseReadiness readiness,
    IOptions<ProjectsOptions> options,
    ILogger<WebOriginRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Startup failed; the host is stopping and logs why.
            return;
        }

        using var timer = new PeriodicTimer(options.Value.OriginsRefreshInterval);
        do
        {
            try
            {
                await origins.RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                WebOriginSnapshot.LogRefreshFailed(logger, exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
