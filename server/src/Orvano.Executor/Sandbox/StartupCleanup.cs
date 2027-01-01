using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Removes every container and network this instance left behind before any build or invocation runs (spec 0053,
/// AC-11), so a restart never leaves a stale warm container. Objects of other instances are never touched. Retries
/// until Docker answers; until then builds and invocations wait for it.
/// </summary>
internal sealed class StartupCleanup(DockerClient docker, Naming naming, ILogger<StartupCleanup> logger) : BackgroundService
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Done => _done.Task.IsCompleted;

    /// <summary>Waits for the cleanup; answers <c>503</c> <c>sandbox.docker_unavailable</c> past 10 seconds.</summary>
    public async Task WaitAsync(CancellationToken ct)
    {
        try
        {
            await _done.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        catch (TimeoutException)
        {
            throw new Api.SandboxProblemException(Wire.Sandbox.SandboxErrors.DockerUnavailable,
                "The executor is still cleaning up after its start and cannot reach Docker yet.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var self = Environment.GetEnvironmentVariable("HOSTNAME") ?? "";
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var removed = 0;
                foreach (var container in await docker.ListContainersAsync(naming.InstanceFilter, stoppingToken))
                {
                    var name = container.Names?.FirstOrDefault()?.TrimStart('/');
                    if (name is not null && name.StartsWith(naming.Prefix, StringComparison.Ordinal))
                    {
                        await docker.RemoveContainerAsync(name, stoppingToken);
                        removed++;
                    }
                }

                foreach (var network in await docker.ListNetworksAsync(stoppingToken))
                {
                    if (network.Name is { } name && name.StartsWith(naming.Prefix, StringComparison.Ordinal)
                        && network.Labels?.GetValueOrDefault(Naming.InstanceLabel) == naming.Instance)
                    {
                        if (self.Length > 0)
                        {
                            await docker.DisconnectAsync(name, self, stoppingToken);
                        }

                        await docker.RemoveNetworkAsync(name, stoppingToken);
                        removed++;
                    }
                }

                logger.CleanupDone(removed, naming.Instance);
                _done.TrySetResult();
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.CleanupRetry(e.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
