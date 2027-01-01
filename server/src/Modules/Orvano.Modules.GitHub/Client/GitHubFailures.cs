using System.Globalization;
using Orvano.Contracts;

namespace Orvano.Modules.GitHub.Client;

/// <summary>
/// Maps a GitHub answer that is not a success (spec 0066, AC-11): <c>404</c> not found; <c>401</c> with an
/// installation token, <c>403</c> without a rate limit and a token request's <c>422</c> forbidden; a rate limit with its
/// wait; a <c>401</c> on a JWT call unavailable (most often clock skew); a <c>301</c> on a repository endpoint not found
/// (a renamed or moved repository); anything else unavailable. Messages name no token, URL or body.
/// </summary>
internal static class GitHubFailures
{
    /// <summary>The wait used when GitHub names none.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);

    public static GitHubSourceException For(string operation, GitHubReply reply, GitHubAuth? auth, bool repositoryEndpoint, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (IsRateLimit(reply))
        {
            return new GitHubSourceException(GitHubSourceFailure.RateLimited, "GitHub's rate limit was reached.", Wait(reply, time ?? TimeProvider.System));
        }

        return reply.Status switch
        {
            404 => new GitHubSourceException(GitHubSourceFailure.NotFound, $"GitHub found nothing for {operation}."),
            301 when repositoryEndpoint => new GitHubSourceException(GitHubSourceFailure.NotFound, "The repository was renamed or moved."),
            401 when auth is { IsJwt: true } => new GitHubSourceException(GitHubSourceFailure.Unavailable,
                "GitHub refused the App's JWT; check this server's clock."),
            401 or 403 => new GitHubSourceException(GitHubSourceFailure.Forbidden, $"GitHub refused the App for {operation}."),
            422 when operation == GitHubOperations.InstallationToken => new GitHubSourceException(GitHubSourceFailure.Forbidden,
                "GitHub refused a token for that repository or permission."),
            _ => new GitHubSourceException(GitHubSourceFailure.Unavailable,
                string.Create(CultureInfo.InvariantCulture, $"GitHub answered {reply.Status} for {operation}.")),
        };
    }

    /// <summary>A <c>429</c>, or a <c>403</c> with no rate limit left, a <c>retry-after</c>, or a body naming a rate limit in its first 4 KiB.</summary>
    public static bool IsRateLimit(GitHubReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        if (reply.Status == 429)
        {
            return true;
        }

        if (reply.Status != 403)
        {
            return false;
        }

        if (reply.RateLimitRemaining == "0" || reply.RetryAfter is not null)
        {
            return true;
        }

        var text = reply.Text;
        return text is not null && (text.Length > 4096 ? text[..4096] : text).Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>retry-after</c> seconds, else <c>x-ratelimit-reset</c> less now when no call is left, clamped to 1 to 3,600
    /// seconds, else <see cref="DefaultWait"/>: with calls left the limit is a secondary one, which that reset is not about.
    /// </summary>
    public static TimeSpan Wait(GitHubReply reply, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(time);
        double? seconds = null;
        if (long.TryParse(reply.RetryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var after))
        {
            seconds = after;
        }
        else if (reply.RateLimitRemaining == "0" && long.TryParse(reply.RateLimitReset, NumberStyles.None, CultureInfo.InvariantCulture, out var reset))
        {
            seconds = reset - time.GetUtcNow().ToUnixTimeSeconds();
        }

        return seconds is { } s ? TimeSpan.FromSeconds(Math.Clamp(s, 1, 3600)) : DefaultWait;
    }
}

/// <summary>The operation names of calls to GitHub, used in logs and the <c>orvano.github.requests</c> tags.</summary>
internal static class GitHubOperations
{
    public const string ManifestConversion = "manifest_conversion";
    public const string Installations = "installations";
    public const string InstallationToken = "installation_token";
    public const string RevokeToken = "revoke_token";
    public const string InstallationRepositories = "installation_repositories";
    public const string RepositoryInstallation = "repository_installation";
    public const string Repository = "repository";
    public const string BranchHead = "branch_head";
    public const string Archive = "archive";
    public const string HookDeliveries = "hook_deliveries";
    public const string EditComment = "edit_comment";
    public const string CreateComment = "create_comment";
}
