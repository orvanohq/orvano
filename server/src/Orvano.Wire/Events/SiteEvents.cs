using System.Text.Json.Serialization;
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
/// <param name="ApprovalId">The approval this delete ran for (spec 0090), or <see langword="null"/> (left out) for a direct delete.</param>
public sealed record SiteDeleted(SiteId SiteId, string Name, long DeploymentsDeleted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalId? ApprovalId = null)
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
/// <param name="Status"><c>ready</c> for a static deployment, <c>queued</c> for a Next.js build, <c>failed</c> for a deployment from GitHub that could not be made.</param>
/// <param name="Source"><c>upload</c> or <c>github</c> (spec 0087).</param>
/// <param name="GitCommit">The commit a deployment from GitHub took, or null.</param>
public sealed record SiteDeploymentCreated(SiteDeploymentId DeploymentId, SiteId SiteId, string Site, string ArchiveFormat, int FileCount, long TotalBytes,
    string? Fallback, string Kind, string Status, string Source, string? GitCommit)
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
/// <param name="Kind"><c>nextjs</c>, or <c>static</c> for a deployment from GitHub that failed (spec 0087).</param>
/// <param name="Status">Its status after the change.</param>
/// <param name="FailureReason">Why the build failed, or null.</param>
/// <param name="ExitCode">The build command's exit code with <c>exit_code</c>, else null.</param>
/// <param name="DurationMs">From the build's start to its end, when it ended after starting; else null.</param>
/// <param name="Source"><c>upload</c> or <c>github</c> (spec 0087).</param>
/// <param name="GitCommit">The commit a deployment from GitHub took, or null.</param>
public sealed record SiteDeploymentBuildChanged(SiteId SiteId, string Site, SiteDeploymentId DeploymentId, string Kind, string Status, string? FailureReason,
    long? ExitCode, long? DurationMs, string Source, string? GitCommit)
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

/// <summary>The payload of the <c>site_github_link.*</c> events (spec 0087, AC-17): where a site deploys from.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="RepositoryId">GitHub's repository ID.</param>
/// <param name="Repository">The repository's <c>owner/name</c> when linked.</param>
/// <param name="ProductionBranch">The branch whose pushes deploy to production.</param>
/// <param name="Folder">The folder the site deploys, empty for the root.</param>
/// <param name="Previews"><c>all</c>, <c>pull_requests</c> or <c>none</c>.</param>
public sealed record SiteGitHubLinkChanged(SiteId SiteId, string Site, long RepositoryId, string Repository, string ProductionBranch, string Folder, string Previews)
{
    /// <summary><c>site_github_link.created</c>.</summary>
    public const string CreatedType = "site_github_link.created";

    /// <summary><c>site_github_link.updated</c>.</summary>
    public const string UpdatedType = "site_github_link.updated";

    /// <summary><c>site_github_link.deleted</c>.</summary>
    public const string DeletedType = "site_github_link.deleted";

    /// <summary><c>site_github_link.created</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteGitHubLinkChanged> Created { get; } = new(
        CreatedType,
        "A site was linked to GitHub",
        "Sent when a site is linked to a repository, a production branch and a folder, so pushes deploy it.",
        OrvanoJsonContext.Default.SiteGitHubLinkChanged);

    /// <summary><c>site_github_link.updated</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteGitHubLinkChanged> Updated { get; } = new(
        UpdatedType,
        "A site's GitHub link changed",
        "Sent when a site's linked repository, production branch, folder or preview setting changes.",
        OrvanoJsonContext.Default.SiteGitHubLinkChanged);

    /// <summary><c>site_github_link.deleted</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteGitHubLinkChanged> Deleted { get; } = new(
        DeletedType,
        "A site's GitHub link was removed",
        "Sent when a site's GitHub link is removed by itself; pushes no longer deploy it. Deleting the site removes its link without this event.",
        OrvanoJsonContext.Default.SiteGitHubLinkChanged);
}

/// <summary>The payload of the <c>site_alias.*</c> events (spec 0087, AC-17): a branch's or pull request's stable address of a site.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="Label">The alias part of the host label, such as <c>pr-12</c>.</param>
/// <param name="Kind"><c>branch</c> or <c>pull_request</c>.</param>
/// <param name="Branch">The branch, or the pull request's head branch.</param>
/// <param name="PullRequest">The pull request's number, or null.</param>
/// <param name="DeploymentId">The deployment it serves after the change, or null.</param>
/// <param name="Closed">Whether its pull request is closed.</param>
public sealed record SiteAliasChanged(SiteId SiteId, string Site, string Label, string Kind, string Branch, int? PullRequest, SiteDeploymentId? DeploymentId,
    bool Closed)
{
    /// <summary><c>site_alias.created</c>.</summary>
    public const string CreatedType = "site_alias.created";

    /// <summary><c>site_alias.updated</c>.</summary>
    public const string UpdatedType = "site_alias.updated";

    /// <summary><c>site_alias.deleted</c>.</summary>
    public const string DeletedType = "site_alias.deleted";

    /// <summary><c>site_alias.created</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteAliasChanged> Created { get; } = new(
        CreatedType,
        "A site alias was made",
        "Sent when a branch or an open pull request of a linked repository gets its own stable address of a site.",
        OrvanoJsonContext.Default.SiteAliasChanged);

    /// <summary><c>site_alias.updated</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteAliasChanged> Updated { get; } = new(
        UpdatedType,
        "A site alias moved",
        "Sent when an alias moves to a newer deployment, or its pull request closes or opens again.",
        OrvanoJsonContext.Default.SiteAliasChanged);

    /// <summary><c>site_alias.deleted</c>, registered by the Sites module.</summary>
    public static EventDefinition<SiteAliasChanged> Deleted { get; } = new(
        DeletedType,
        "A site alias was removed",
        "Sent when an alias is removed: its branch was deleted, the link changed or went, or the preview prune removed it.",
        OrvanoJsonContext.Default.SiteAliasChanged);
}

/// <summary>The payload of <c>site_deployment.deleted</c> (spec 0087, AC-13): a GitHub preview deployment the prune removed.</summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="DeploymentId">The deployment.</param>
/// <param name="Kind"><c>static</c> or <c>nextjs</c>.</param>
/// <param name="Reason">Why: <c>retention</c>.</param>
public sealed record SiteDeploymentDeleted(SiteId SiteId, string Site, SiteDeploymentId DeploymentId, string Kind, string Reason)
{
    /// <summary>The event type.</summary>
    public const string Type = "site_deployment.deleted";

    /// <summary>The definition, registered by the Sites module.</summary>
    public static EventDefinition<SiteDeploymentDeleted> Definition { get; } = new(
        Type,
        "A preview deployment was deleted",
        "Sent when the daily preview prune deletes a GitHub preview deployment that no pointer, alias or custom domain names, past the retention.",
        OrvanoJsonContext.Default.SiteDeploymentDeleted);
}
