using System.ComponentModel.DataAnnotations;

namespace Orvano.Modules.GitHub.App;

/// <summary>Starts the GitHub App manifest flow (spec 0066, AC-2).</summary>
internal sealed class StartManifestRequest
{
    /// <summary><c>user</c> (the App belongs to the GitHub account that finishes the flow) or <c>organization</c>.</summary>
    [Required]
    public string? Owner { get; init; }

    /// <summary>With <c>owner</c> <c>organization</c>: the organization's GitHub login, such as <c>acme</c>.</summary>
    public string? Organization { get; init; }

    /// <summary>The App's name on GitHub, 1 to 34 characters. Default <c>Orvano</c> and the public URL's host.</summary>
    public string? Name { get; init; }
}

/// <summary>What the browser posts to GitHub to make the App (spec 0066, AC-2).</summary>
/// <param name="ActionUrl">Where the browser posts the form; null in a dry run.</param>
/// <param name="Manifest">The JSON text to post in the form field <c>manifest</c>; null in a dry run.</param>
/// <param name="ExpiresAt">When the flow stops being usable, one hour on; null in a dry run.</param>
internal sealed record GitHubManifest(string? ActionUrl, string? Manifest, DateTimeOffset? ExpiresAt);

/// <summary>The instance's GitHub App and how GitHub reaches it (spec 0066, AC-4). Never a key or secret.</summary>
/// <param name="App">The App, or null when none is set up.</param>
/// <param name="WebhookUrl">Where GitHub sends pushes: the public URL and <c>/github/webhook</c>.</param>
/// <param name="LastDeliveryAt">When the newest delivery was received, or null.</param>
/// <param name="PublicUrlCheck">Whether GitHub could reach the public URL.</param>
internal sealed record GitHubAppStatus(GitHubAppInfo? App, string WebhookUrl, DateTimeOffset? LastDeliveryAt, GitHubPublicUrlCheck PublicUrlCheck);

/// <summary>The App as GitHub made it.</summary>
/// <param name="AppId">GitHub's ID of the App.</param>
/// <param name="Slug">Its slug on GitHub.</param>
/// <param name="Name">Its name.</param>
/// <param name="Owner">The account that owns it.</param>
/// <param name="OwnerType"><c>user</c> or <c>organization</c>.</param>
/// <param name="HtmlUrl">Its page on GitHub.</param>
/// <param name="InstallUrl">Where to install it on accounts and repositories.</param>
/// <param name="SettingsUrl">Its settings on GitHub, where it is also deleted.</param>
/// <param name="CreatedAt">When it was set up here.</param>
internal sealed record GitHubAppInfo(long AppId, string Slug, string Name, string Owner, string OwnerType, string HtmlUrl, string InstallUrl, string SettingsUrl,
    DateTimeOffset CreatedAt);

/// <summary>Whether GitHub could reach this instance (spec 0066, AC-12).</summary>
/// <param name="Result"><c>unreachable</c>, <c>unlikely</c>, <c>unknown</c> or <c>likely</c>.</param>
/// <param name="Reason">Why, in words.</param>
internal sealed record GitHubPublicUrlCheck(string Result, string Reason);

/// <summary>The App's newest webhook deliveries as GitHub recorded them (spec 0066, AC-12).</summary>
/// <param name="Data">Up to 10 deliveries, newest first.</param>
/// <param name="Reachable">True when any got a 2xx answer, false when there are some and none did, else null.</param>
/// <param name="LastDeliveryAt">When this instance last received a delivery, or null.</param>
internal sealed record GitHubDeliveries(IReadOnlyList<GitHubDelivery> Data, bool? Reachable, DateTimeOffset? LastDeliveryAt);

/// <summary>One delivery GitHub tried.</summary>
/// <param name="DeliveredAt">When GitHub sent it.</param>
/// <param name="Event">The event, such as <c>push</c>.</param>
/// <param name="StatusCode">The HTTP status this instance answered, or 0 when GitHub got no answer.</param>
/// <param name="Status">GitHub's words for the outcome, such as <c>OK</c> or <c>Invalid HTTP Response: 503</c>.</param>
internal sealed record GitHubDelivery(DateTimeOffset DeliveredAt, string Event, int StatusCode, string Status);

/// <summary>One installation of the App (spec 0066, AC-5).</summary>
/// <param name="Id">GitHub's installation ID.</param>
/// <param name="Account">The account it is installed on.</param>
/// <param name="AccountType"><c>user</c> or <c>organization</c>.</param>
/// <param name="RepositorySelection"><c>all</c> or <c>selected</c>.</param>
/// <param name="HtmlUrl">Where to manage it on GitHub.</param>
/// <param name="PullRequestComments">
/// Whether the installation grants <c>pull_requests: write</c> and sends the <c>pull_request</c> event, which site
/// previews need for pull request aliases and comments (spec 0087, AC-12); false until its owner accepts them on GitHub.
/// </param>
internal sealed record GitHubInstallation(long Id, string Account, string AccountType, string RepositorySelection, string HtmlUrl, bool PullRequestComments);

/// <summary>One repository an installation lets the App read (spec 0066, AC-5).</summary>
/// <param name="Id">GitHub's repository ID.</param>
/// <param name="FullName">Its <c>owner/name</c>.</param>
/// <param name="DefaultBranch">Its default branch.</param>
/// <param name="Private">Whether it is private.</param>
/// <param name="HtmlUrl">Its page on GitHub.</param>
internal sealed record GitHubRepository(long Id, string FullName, string DefaultBranch, bool Private, string HtmlUrl);
