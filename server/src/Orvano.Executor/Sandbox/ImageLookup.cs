using System.Diagnostics.CodeAnalysis;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Whether a build's run image exists (spec 0092, AC-18): the image the executor's own naming gives the project and build,
/// never a name from a request, counted only when it carries this instance's run image labels for that project, the same
/// rule a call checks before it starts a container.
/// </summary>
internal sealed class ImageLookup(DockerClient docker, Naming naming)
{
    /// <summary>
    /// Whether <paramref name="image"/> is a run image of <paramref name="projectId"/> made by this executor instance
    /// (<paramref name="instance"/>): labeled <c>image</c>, the instance and the project, and declaring no volume.
    /// </summary>
    public static bool IsRunImage([NotNullWhen(true)] ImageInspect? image, string instance, string projectId)
    {
        var labels = image?.Config?.Labels;
        return image is not null && labels is not null
            && labels.GetValueOrDefault(Naming.SandboxLabel) == "image"
            && labels.GetValueOrDefault(Naming.InstanceLabel) == instance
            && labels.GetValueOrDefault(Naming.ProjectLabel) == projectId
            && image.Config?.Volumes is not { Count: > 0 };
    }

    /// <summary>The image ID of the build's run image, or null when it does not exist or is not this instance's run image of the project.</summary>
    public async Task<string?> FindAsync(string projectId, string buildId, CancellationToken ct)
    {
        var image = await docker.InspectImageAsync(naming.Image(projectId, buildId), ct);
        return IsRunImage(image, naming.Instance, projectId) && image.Id is { Length: > 0 } id ? id : null;
    }
}
