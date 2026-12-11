using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>Every <c>Sandbox:ReaperInterval</c>, removes idle containers and networks past the idle timeout (spec 0053, AC-6).</summary>
internal sealed class SandboxReaper(
    RunPool pool,
    ProjectNetworks networks,
    SandboxContainers containers,
    StartupCleanup cleanup,
    IOptions<ExecutorSettings> options,
    ILogger<SandboxReaper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.Sandbox.ReaperInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!cleanup.Done)
            {
                continue;
            }

            try
            {
                await ReapOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is DockerException or DockerUnavailableException)
            {
                logger.ReaperFailed(e.Message);
            }
        }
    }

    public async Task ReapOnceAsync(CancellationToken ct)
    {
        foreach (var expired in pool.TakeExpired(options.Value.Sandbox.IdleTimeout))
        {
            await containers.RemoveAsync(expired.Name, expired.Lease);
        }

        await networks.RemoveIdleAsync(ct);
    }
}
