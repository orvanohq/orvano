using System.ComponentModel.DataAnnotations;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Sites;

// The GitHub link, alias and deploy shapes of spec 0087, shared by orvano and the CLI.

/// <summary>Where a deployment from GitHub took its source (spec 0087, AC-16).</summary>
/// <param name="Repository">The repository's <c>owner/name</c> at the push.</param>
/// <param name="Branch">The branch.</param>
/// <param name="Commit">The commit, 40 lowercase hex characters.</param>
/// <param name="PushedAt">When the push reached Orvano, or when deploy now ran; a branch's deployments are made in this order.</param>
/// <param name="Target"><c>production</c> (the link's production branch) or <c>preview</c>.</param>
public sealed record SiteDeploymentGit(string Repository, string Branch, string Commit, DateTimeOffset PushedAt, string Target);

/// <summary>
/// Where a site deploys from on GitHub (spec 0087, AC-2): pushes to the production branch deploy to production, other
/// branches deploy previews as <see cref="Previews"/> says.
/// </summary>
/// <param name="SiteId">The site.</param>
/// <param name="Site">The site's name.</param>
/// <param name="RepositoryId">GitHub's repository ID; the link follows the repository through renames by it.</param>
/// <param name="Repository">The repository's <c>owner/name</c> as GitHub gave it when linked.</param>
/// <param name="ProductionBranch">The branch whose pushes deploy to production.</param>
/// <param name="Folder">The folder of the repository the site deploys, empty for the repository root.</param>
/// <param name="Previews"><c>all</c> (every other branch deploys a preview), <c>pull_requests</c> (only branches with an open pull request) or <c>none</c>.</param>
/// <param name="LastDeployment">The site's newest deployment from GitHub, or null.</param>
/// <param name="CreatedAt">When the link was made.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record SiteGitHubLink(SiteId SiteId, string Site, long RepositoryId, string Repository, string ProductionBranch, string Folder, string Previews,
    SiteGitHubLastDeployment? LastDeployment, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A site's newest deployment from GitHub.</summary>
/// <param name="Id">The deployment.</param>
/// <param name="Status">Its status.</param>
/// <param name="Git">Where it took its source.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record SiteGitHubLastDeployment(SiteDeploymentId Id, string Status, SiteDeploymentGit Git, DateTimeOffset CreatedAt);

/// <summary>Links a site to a GitHub repository, a production branch and a folder (spec 0087, AC-2).</summary>
public sealed class SetSiteGitHubLinkRequest
{
    /// <summary>The repository as <c>owner/name</c>, which the GitHub App must be installed on.</summary>
    [Required]
    public string? Repository { get; init; }

    /// <summary>The branch whose pushes deploy to production: a valid git branch name of 1 to 255 bytes.</summary>
    [Required]
    public string? ProductionBranch { get; init; }

    /// <summary>The folder the site deploys, relative to the repository root, with no leading or trailing <c>/</c>. Empty or left out for the root.</summary>
    public string? Folder { get; init; }

    /// <summary>Which other branches deploy previews: <c>all</c> (the default), <c>pull_requests</c> or <c>none</c>.</summary>
    public string? Previews { get; init; }
}

/// <summary>Deploys a branch head of a linked site now (spec 0087, AC-14).</summary>
public sealed class DeploySiteGitHubRequest
{
    /// <summary>The branch to deploy; left out for the link's production branch.</summary>
    public string? Branch { get; init; }
}

/// <summary>What deploy now queued (spec 0087, AC-14).</summary>
/// <param name="Branch">The branch.</param>
/// <param name="Commit">Its head commit, which the queued deploy fetches.</param>
/// <param name="Target"><c>production</c> or <c>preview</c>.</param>
public sealed record SiteGitHubDeploy(string Branch, string Commit, string Target);

/// <summary>A stable address of a site for a branch or a pull request (spec 0087, AC-15).</summary>
/// <param name="Label">The alias part of its host label, such as <c>pr-12</c> or <c>feature-login</c>.</param>
/// <param name="Url">Its address, <c>&lt;label&gt;--&lt;site&gt;</c> under the sites domain, or null when the instance has none.</param>
/// <param name="Kind"><c>branch</c> or <c>pull_request</c>.</param>
/// <param name="Branch">The branch, or the pull request's head branch.</param>
/// <param name="PullRequest">The pull request's number, or null for a branch alias.</param>
/// <param name="DeploymentId">The deployment it serves, or null when it serves none yet (or is closed).</param>
/// <param name="Closed">Whether its pull request is closed; a closed alias serves nothing.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record SiteAlias(string Label, string? Url, string Kind, string Branch, int? PullRequest, SiteDeploymentId? DeploymentId, bool Closed,
    DateTimeOffset UpdatedAt);

/// <summary>The values of a link's <c>previews</c> (spec 0087, AC-2).</summary>
public static class SitePreviews
{
    /// <summary>Every branch other than the production branch deploys a preview.</summary>
    public const string All = "all";

    /// <summary>Only branches with an open pull request deploy a preview.</summary>
    public const string PullRequests = "pull_requests";

    /// <summary>Only the production branch deploys.</summary>
    public const string None = "none";

    /// <summary>Whether <paramref name="value"/> is one of the three.</summary>
    public static bool IsValid(string? value) => value is All or PullRequests or None;
}
