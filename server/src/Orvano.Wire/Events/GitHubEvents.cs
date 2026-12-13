using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>
/// The payload of the <c>github_app.*</c> events (spec 0066, AC-13): the instance's GitHub App, never a key or secret.
/// Instance level, so no project.
/// </summary>
/// <param name="AppId">GitHub's ID of the App.</param>
/// <param name="Slug">The App's slug on GitHub.</param>
/// <param name="Owner">The account that owns it on GitHub.</param>
/// <param name="OwnerType"><c>user</c> or <c>organization</c>.</param>
public sealed record GitHubAppChanged(long AppId, string Slug, string Owner, string OwnerType)
{
    /// <summary><c>github_app.created</c>.</summary>
    public const string CreatedType = "github_app.created";

    /// <summary><c>github_app.deleted</c>.</summary>
    public const string DeletedType = "github_app.deleted";

    /// <summary><c>github_app.created</c>, registered by the GitHub module.</summary>
    public static EventDefinition<GitHubAppChanged> Created { get; } = new(
        CreatedType,
        "The GitHub App was set up",
        "Sent when an admin finishes the GitHub App manifest flow and the instance stores its new App. The App's keys and secrets are never in the payload.",
        OrvanoJsonContext.Default.GitHubAppChanged);

    /// <summary><c>github_app.deleted</c>, registered by the GitHub module.</summary>
    public static EventDefinition<GitHubAppChanged> Deleted { get; } = new(
        DeletedType,
        "The GitHub App was removed",
        "Sent when an admin removes the instance's GitHub App and its sealed keys. Function links stay; the App on GitHub is deleted there.",
        OrvanoJsonContext.Default.GitHubAppChanged);
}

/// <summary>The payload of the <c>function_github_link.*</c> events (spec 0066, AC-8, AC-13): where a function deploys from.</summary>
/// <param name="FunctionId">The function.</param>
/// <param name="Function">The function's name.</param>
/// <param name="RepositoryId">GitHub's repository ID.</param>
/// <param name="Repository">The repository's <c>owner/name</c> when linked.</param>
/// <param name="Branch">The branch whose pushes deploy it.</param>
/// <param name="Folder">The folder of the repository that holds the function, empty for the root.</param>
public sealed record FunctionGitHubLinkChanged(FunctionId FunctionId, string Function, long RepositoryId, string Repository, string Branch, string Folder)
{
    /// <summary><c>function_github_link.created</c>.</summary>
    public const string CreatedType = "function_github_link.created";

    /// <summary><c>function_github_link.updated</c>.</summary>
    public const string UpdatedType = "function_github_link.updated";

    /// <summary><c>function_github_link.deleted</c>.</summary>
    public const string DeletedType = "function_github_link.deleted";

    /// <summary><c>function_github_link.created</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionGitHubLinkChanged> Created { get; } = new(
        CreatedType,
        "A function was linked to GitHub",
        "Sent when a function is linked to a repository, a branch and a folder, so pushes to that branch build and deploy it.",
        OrvanoJsonContext.Default.FunctionGitHubLinkChanged);

    /// <summary><c>function_github_link.updated</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionGitHubLinkChanged> Updated { get; } = new(
        UpdatedType,
        "A function's GitHub link changed",
        "Sent when a function's linked repository, branch or folder changes.",
        OrvanoJsonContext.Default.FunctionGitHubLinkChanged);

    /// <summary><c>function_github_link.deleted</c>, registered by the Functions module.</summary>
    public static EventDefinition<FunctionGitHubLinkChanged> Deleted { get; } = new(
        DeletedType,
        "A function's GitHub link was removed",
        "Sent when a function's GitHub link is removed by itself; pushes no longer deploy it. Deleting the function removes its link without this event.",
        OrvanoJsonContext.Default.FunctionGitHubLinkChanged);
}
