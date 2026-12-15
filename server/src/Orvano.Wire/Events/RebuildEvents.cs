using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The image rebuild events of spec 0092 (AC-18): after an instance restore, a run image the executor no longer holds is
// built again from the kept source. No payload holds an image ID, a byte of source or a log line.

/// <summary>The payload of the <c>function_build.rebuilt</c> event.</summary>
/// <param name="BuildId">The build whose image was built again.</param>
/// <param name="FunctionId">Its function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Rebuilt">Whether the image was built again; false when the rebuild could not run or failed.</param>
/// <param name="FailureReason">When <paramref name="Rebuilt"/> is false, why (a <c>function_build</c> failure reason such as <c>source_missing</c>); else null.</param>
public sealed record FunctionBuildRebuilt(BuildId BuildId, FunctionId FunctionId, string Function, bool Rebuilt, string? FailureReason)
{
    /// <summary><c>function_build.rebuilt</c>.</summary>
    public const string Type = "function_build.rebuilt";

    /// <summary><c>function_build.rebuilt</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionBuildRebuilt> Definition { get; } = new(
        Type,
        "A function build's image was rebuilt",
        "Sent after an instance restore when an active deployment's run image was missing and Orvano built it again from the build's kept source, with the same runtime and base image. rebuilt is false, with failure_reason, when it could not: the source was gone (source_missing) or the build failed; deploy the function again then.",
        OrvanoJsonContext.Default.FunctionBuildRebuilt);
}

/// <summary>The payload of the <c>site_deployment.rebuilt</c> event.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="DeploymentId">The Next.js deployment whose image was built again.</param>
/// <param name="Rebuilt">Whether the image was built again; false when the rebuild could not run or failed.</param>
/// <param name="FailureReason">When <paramref name="Rebuilt"/> is false, why (a build failure reason such as <c>source_missing</c>); else null.</param>
public sealed record SiteDeploymentRebuilt(SiteId SiteId, string Site, SiteDeploymentId DeploymentId, bool Rebuilt, string? FailureReason)
{
    /// <summary><c>site_deployment.rebuilt</c>.</summary>
    public const string Type = "site_deployment.rebuilt";

    /// <summary><c>site_deployment.rebuilt</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentRebuilt> Definition { get; } = new(
        Type,
        "A Next.js deployment's image was rebuilt",
        "Sent after an instance restore when a ready production or alias deployment's run image was missing and Orvano built it again from the deployment's kept source, with the same base image. rebuilt is false, with failure_reason, when it could not: the source was gone (source_missing) or the build failed; deploy the site again then.",
        OrvanoJsonContext.Default.SiteDeploymentRebuilt);
}
