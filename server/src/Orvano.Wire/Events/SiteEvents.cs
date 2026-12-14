using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The site and site deployment events of spec 0076. No payload holds an environment value, a file path or a byte of a file.

/// <summary>The payload of the <c>site.created</c> and <c>site.updated</c> events.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Name">Its name, which is its host label.</param>
/// <param name="EnvProduction">The names of its production environment variables after the change, in ordinal order; never a value.</param>
/// <param name="EnvPreview">The names of its preview environment variables after the change, in ordinal order; never a value.</param>
/// <param name="Framework">How its next uploads are treated: <c>static</c> or <c>nextjs</c> (spec 0082).</param>
public sealed record SiteChanged(SiteId SiteId, string Name, IReadOnlyList<string> EnvProduction, IReadOnlyList<string> EnvPreview, string Framework)
{
    /// <summary>The type of a new site.</summary>
    public const string CreatedType = "site.created";

    /// <summary>The type of an environment change.</summary>
    public const string UpdatedType = "site.updated";

    /// <summary><c>site.created</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteChanged> Created { get; } = new(
        CreatedType,
        "A site was created",
        "Sent when a developer creates a site, with its name and the names of its environment variables. It has no deployment yet.",
        OrvanoJsonContext.Default.SiteChanged);

    /// <summary><c>site.updated</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteChanged> Updated { get; } = new(
        UpdatedType,
        "A site's settings changed",
        "Sent when a site's production or preview environment variables or its framework change. The payload names the variables, never their values; pages read the new values within seconds.",
        OrvanoJsonContext.Default.SiteChanged);
}

/// <summary>The payload of the <c>site.deleted</c> event.</summary>
/// <param name="SiteId">The deleted site.</param>
/// <param name="Name">Its name, free again for any project.</param>
/// <param name="DeploymentsDeleted">How many deployments were deleted with it; none of them sends its own event.</param>
public sealed record SiteDeleted(SiteId SiteId, string Name, long DeploymentsDeleted)
{
    /// <summary>The event type.</summary>
    public const string Type = "site.deleted";

    /// <summary>The definition, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeleted> Definition { get; } = new(
        Type,
        "A site was deleted",
        "Sent when a site is deleted with every deployment it had. Its addresses stop answering at once and its files are removed soon after.",
        OrvanoJsonContext.Default.SiteDeleted);
}

/// <summary>The payload of the <c>site.promoted</c> and <c>site.rolled_back</c> events: the site's two pointers after the move.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Name">Its name.</param>
/// <param name="ProductionDeploymentId">The deployment its production address serves now.</param>
/// <param name="PreviousProductionDeploymentId">The deployment it served before, or null.</param>
public sealed record SitePointersMoved(SiteId SiteId, string Name, SiteDeploymentId? ProductionDeploymentId, SiteDeploymentId? PreviousProductionDeploymentId)
{
    /// <summary>The type of a promote.</summary>
    public const string PromotedType = "site.promoted";

    /// <summary>The type of a rollback.</summary>
    public const string RolledBackType = "site.rolled_back";

    /// <summary><c>site.promoted</c>, registered by the Sites module.</summary>
    public static EventDefinition<SitePointersMoved> Promoted { get; } = new(
        PromotedType,
        "A deployment went to production",
        "Sent when a deployment of a site is promoted to its production address, by a promote or an upload with promote=true. The deployment it replaces becomes the one a rollback returns to.",
        OrvanoJsonContext.Default.SitePointersMoved);

    /// <summary><c>site.rolled_back</c>, registered by the Sites module.</summary>
    public static EventDefinition<SitePointersMoved> RolledBack { get; } = new(
        RolledBackType,
        "A site was rolled back",
        "Sent when a site's production address goes back to its previous deployment; the two swap, so a second rollback undoes the first.",
        OrvanoJsonContext.Default.SitePointersMoved);
}

/// <summary>The payload of the <c>site_deployment.created</c> event.</summary>
/// <param name="DeploymentId">The new deployment.</param>
/// <param name="SiteId">Its site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="ArchiveFormat">What was uploaded: <c>zip</c> or <c>tar_gz</c>.</param>
/// <param name="FileCount">How many files it holds.</param>
/// <param name="TotalBytes">The bytes of all its files.</param>
/// <param name="Fallback">The file it serves for an unknown route, or null.</param>
/// <param name="Kind">What it serves: <c>static</c> files or a <c>nextjs</c> server (spec 0082).</param>
/// <param name="Status"><c>ready</c> for a static deployment, <c>queued</c> for a Next.js build.</param>
public sealed record SiteDeploymentCreated(SiteDeploymentId DeploymentId, SiteId SiteId, string Site, string ArchiveFormat, int FileCount, long TotalBytes,
    string? Fallback, string Kind, string Status)
{
    /// <summary>The event type.</summary>
    public const string Type = "site_deployment.created";

    /// <summary>The definition, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentCreated> Definition { get; } = new(
        Type,
        "A site deployment was uploaded",
        "Sent when an upload becomes a new deployment of a site. A deployment never changes; it is served at its own preview address until it is promoted.",
        OrvanoJsonContext.Default.SiteDeploymentCreated);
}

/// <summary>
/// The payload of the build events of a Next.js deployment (spec 0082, AC-15): <c>site_deployment.build_started</c>,
/// <c>site_deployment.ready</c>, <c>site_deployment.build_failed</c> and <c>site_deployment.expired</c>. It never holds an
/// image, a source path or a log line.
/// </summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="DeploymentId">The deployment.</param>
/// <param name="Kind">Always <c>nextjs</c> today.</param>
/// <param name="Status">Its status after the change.</param>
/// <param name="FailureReason">Why the build failed, or null.</param>
/// <param name="ExitCode">The build command's exit code with <c>exit_code</c>, else null.</param>
/// <param name="DurationMs">From the build's start to its end, when it ended after starting; else null.</param>
public sealed record SiteDeploymentBuildChanged(SiteId SiteId, string Site, SiteDeploymentId DeploymentId, string Kind, string Status, string? FailureReason,
    long? ExitCode, long? DurationMs)
{
    /// <summary>The type of a build the executor started.</summary>
    public const string BuildStartedType = "site_deployment.build_started";

    /// <summary>The type of a build that succeeded.</summary>
    public const string ReadyType = "site_deployment.ready";

    /// <summary>The type of a build that failed.</summary>
    public const string BuildFailedType = "site_deployment.build_failed";

    /// <summary>The type of a deployment whose image retention removed.</summary>
    public const string ExpiredType = "site_deployment.expired";

    /// <summary><c>site_deployment.build_started</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentBuildChanged> BuildStarted { get; } = new(
        BuildStartedType,
        "A Next.js build started",
        "Sent when the build sandbox starts building a Next.js deployment's uploaded source.",
        OrvanoJsonContext.Default.SiteDeploymentBuildChanged);

    /// <summary><c>site_deployment.ready</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentBuildChanged> Ready { get; } = new(
        ReadyType,
        "A Next.js deployment is ready",
        "Sent when a Next.js deployment's build succeeded. It is served at its preview address and may be promoted; an upload with promote=true goes to production in the same step.",
        OrvanoJsonContext.Default.SiteDeploymentBuildChanged);

    /// <summary><c>site_deployment.build_failed</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentBuildChanged> BuildFailed { get; } = new(
        BuildFailedType,
        "A Next.js build failed",
        "Sent when a Next.js deployment's build failed, with the reason. Its build log says what went wrong; deploy again once it is fixed.",
        OrvanoJsonContext.Default.SiteDeploymentBuildChanged);

    /// <summary><c>site_deployment.expired</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentBuildChanged> Expired { get; } = new(
        ExpiredType,
        "A Next.js deployment expired",
        "Sent when image retention removes an older Next.js deployment's image. Its row and log stay; its preview address answers 410.",
        OrvanoJsonContext.Default.SiteDeploymentBuildChanged);
}
