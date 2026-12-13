using Orvano.Wire.Errors;

namespace Orvano.Contracts;

/// <summary>The GitHub codes (spec 0066), registered by the GitHub module and answered by it and by Functions' link endpoints.</summary>
public static class GitHubErrors
{
    /// <summary>The docs page every code links.</summary>
    public const string Docs = "/docs/functions/github-deploys/";

    /// <summary>The docs section on deploying from CI.</summary>
    public const string CiDocs = "/docs/functions/github-deploys/#deploy-from-ci";

    /// <summary><c>github.app_exists</c>.</summary>
    public static readonly ErrorDefinition AppExists = new("github.app_exists", 409, "A GitHub App is already set up",
        "This instance already has its GitHub App. One instance has one App.",
        "Use the App that is set up, or remove it in Instance settings, GitHub, and create a new one.",
        Docs);

    /// <summary><c>github.app_not_configured</c>.</summary>
    public static readonly ErrorDefinition AppNotConfigured = new("github.app_not_configured", 409, "No GitHub App is set up",
        "This instance has no GitHub App yet, so it cannot talk to GitHub or take pushes.",
        "An admin creates the App in Instance settings, GitHub.",
        Docs);

    /// <summary><c>github.public_url_unreachable</c>.</summary>
    public static readonly ErrorDefinition PublicUrlUnreachable = new("github.public_url_unreachable", 409, "GitHub cannot reach this instance",
        "The instance's public URL (Api:PublicUrl) points at this machine or a private network, so GitHub could never send it a push.",
        "Deploy from CI with orvano functions deploy and an agent token instead, or give the instance a public URL.",
        CiDocs);

    /// <summary><c>github.installation_not_found</c>.</summary>
    public static readonly ErrorDefinition InstallationNotFound = new("github.installation_not_found", 404, "No such installation",
        "The GitHub App has no installation with that ID.",
        "List the installations again; the App may have been uninstalled.",
        Docs);

    /// <summary><c>github.repository_not_found</c>.</summary>
    public static readonly ErrorDefinition RepositoryNotFound = new("github.repository_not_found", 422, "The App cannot read that repository",
        "GitHub says the App is not installed on that repository, does not have it selected, or the repository does not exist (or moved).",
        "Install the GitHub App on the repository (Instance settings, GitHub, Install on GitHub), then try again with its current owner/name.",
        Docs);

    /// <summary><c>github.branch_not_found</c>.</summary>
    public static readonly ErrorDefinition BranchNotFound = new("github.branch_not_found", 422, "No such branch",
        "The repository has no branch by that name, or it is empty.",
        "Check the branch name, or push a commit to it first.",
        Docs);

    /// <summary><c>github.rate_limited</c>.</summary>
    public static readonly ErrorDefinition RateLimited = new("github.rate_limited", 429, "GitHub's rate limit was reached",
        "GitHub refused the call because the App used up its rate limit.",
        "Wait for Retry-After seconds and try again.",
        Docs);

    /// <summary><c>github.unavailable</c>.</summary>
    public static readonly ErrorDefinition Unavailable = new("github.unavailable", 502, "GitHub did not answer as expected",
        "GitHub failed, timed out or answered in a shape Orvano does not expect, or the App's sealed keys could not be opened.",
        "Try again shortly. If it keeps failing, check GitHub's status page and the instance's master key.",
        Docs);

    /// <summary><c>github.delivery_invalid</c>.</summary>
    public static readonly ErrorDefinition DeliveryInvalid = new("github.delivery_invalid", 400, "That is not a GitHub delivery",
        "The request lacks a valid X-GitHub-Event, X-GitHub-Delivery or X-Hub-Signature-256 header.",
        "Only GitHub sends to this URL.",
        Docs);

    /// <summary><c>github.signature_invalid</c>.</summary>
    public static readonly ErrorDefinition SignatureInvalid = new("github.signature_invalid", 401, "The signature does not check out",
        "The delivery's X-Hub-Signature-256 does not match its body under the App's webhook secret, or it names another App.",
        "Only GitHub sends to this URL. If the App was made again, its old webhook no longer counts.",
        Docs);

    /// <summary><c>github.delivery_too_large</c>.</summary>
    public static readonly ErrorDefinition DeliveryTooLarge = new("github.delivery_too_large", 413, "That delivery is too large",
        "The delivery's body is larger than GitHub:MaxWebhookKb.",
        "Only GitHub sends to this URL.",
        Docs);

    /// <summary><c>github.too_many_requests</c>.</summary>
    public static readonly ErrorDefinition TooManyRequests = new("github.too_many_requests", 429, "Too many requests from this address",
        "This address sent more requests a minute than GitHub:WebhookRateLimit or GitHub:CallbackRateLimit allows.",
        "Wait a minute and try again.",
        Docs);

    /// <summary><c>github.delivery_failed</c>.</summary>
    public static readonly ErrorDefinition DeliveryFailed = new("github.delivery_failed", 500, "The delivery could not be handled",
        "Something failed while the push was routed; nothing from it was kept, so GitHub's redelivery is handled as new.",
        "Redeliver it from the App's settings on GitHub (Advanced, Recent Deliveries), or deploy the branch head now.",
        Docs);

    /// <summary>Every code, for <c>AddErrors</c>.</summary>
    public static readonly IReadOnlyList<ErrorDefinition> All =
    [
        AppExists, AppNotConfigured, PublicUrlUnreachable, InstallationNotFound, RepositoryNotFound, BranchNotFound, RateLimited, Unavailable,
        DeliveryInvalid, SignatureInvalid, DeliveryTooLarge, TooManyRequests, DeliveryFailed,
    ];
}
