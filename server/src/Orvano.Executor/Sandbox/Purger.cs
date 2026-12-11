using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>Removes one function image, or everything of a project (spec 0053, AC-5 and AC-11).</summary>
internal sealed class Purger(
    DockerClient docker,
    DockerGate gate,
    RunPool pool,
    BuildRunner builds,
    ProjectNetworks networks,
    SandboxContainers containers,
    Naming naming,
    ILogger<Purger> logger)
{
    public async Task DeleteImageAsync(string projectId, string buildId, CancellationToken ct)
    {
        await RequireDockerAsync(ct);
        var reference = naming.Image(projectId, buildId);
        var image = await docker.InspectImageAsync(reference, ct);
        if (image?.Id is { } id)
        {
            foreach (var container in pool.TakeAll(c => c.ProjectId == projectId && c.ImageId == id))
            {
                await containers.RemoveAsync(container.Name, container.Lease);
            }
        }

        await docker.RemoveImageAsync(reference, ct);
        logger.ImageDeleted(buildId, projectId);
    }

    public async Task ForgetProjectAsync(string projectId, CancellationToken ct)
    {
        await RequireDockerAsync(ct);
        builds.CancelProject(projectId);
        foreach (var container in pool.TakeAll(c => c.ProjectId == projectId))
        {
            await containers.RemoveAsync(container.Name, container.Lease);
        }

        foreach (var image in await docker.ListImagesAsync($"{Naming.ProjectLabel}={projectId}", ct))
        {
            foreach (var tag in image.RepoTags ?? [])
            {
                if (tag.StartsWith(naming.ImageRepo(projectId) + ":", StringComparison.Ordinal))
                {
                    await docker.RemoveImageAsync(tag, ct);
                }
            }
        }

        await networks.RemoveAsync(projectId, onlyIfIdle: true, ct);
        logger.ProjectForgotten(projectId);
    }

    private async Task RequireDockerAsync(CancellationToken ct)
    {
        var (docker, _) = await gate.CheckAsync(ct);
        if (!docker.Reachable)
        {
            throw new SandboxProblemException(SandboxErrors.DockerUnavailable);
        }
    }
}
