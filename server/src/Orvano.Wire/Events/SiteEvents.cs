using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The site and site deployment events of spec 0076. No payload holds an environment value, a file path or a byte of a file.

/// <summary>The payload of the <c>site.created</c> and <c>site.updated</c> events.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Name">Its name, which is its host label.</param>
/// <param name="EnvProduction">The names of its production environment variables after the change, in ordinal order; never a value.</param>
/// <param name="EnvPreview">The names of its preview environment variables after the change, in ordinal order; never a value.</param>
public sealed record SiteChanged(SiteId SiteId, string Name, IReadOnlyList<string> EnvProduction, IReadOnlyList<string> EnvPreview)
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
        "A site's environment variables changed",
        "Sent when a site's production or preview environment variables change. The payload names the variables, never their values; pages read the new values within seconds.",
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
public sealed record SiteDeploymentCreated(SiteDeploymentId DeploymentId, SiteId SiteId, string Site, string ArchiveFormat, int FileCount, long TotalBytes,
    string? Fallback)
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
