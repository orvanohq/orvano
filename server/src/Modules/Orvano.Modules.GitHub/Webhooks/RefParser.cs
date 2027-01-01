using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Contracts;
using Orvano.Infrastructure.GitHub;
using Orvano.Modules.GitHub.Source;

namespace Orvano.Modules.GitHub.Webhooks;

/// <summary>What a verified branch deletion asks for (spec 0087, AC-4).</summary>
/// <param name="Deletion">The deletion to route, or null when it is ignored.</param>
/// <param name="Outcome"><c>branch_deleted</c> with a deletion, else <c>ignored</c>, <c>stale</c> or <c>invalid</c>.</param>
internal sealed record BranchDeletionReading(GitHubBranchDeleted? Deletion, string Outcome);

/// <summary>What a verified <c>pull_request</c> asks for (spec 0087, AC-4).</summary>
/// <param name="PullRequest">The event to route, or null when it is ignored.</param>
/// <param name="Outcome"><c>accepted</c> or <c>fork</c> with an event, else <c>ignored</c>, <c>stale</c> or <c>invalid</c>.</param>
internal sealed record PullRequestReading(GitHubPullRequest? PullRequest, string Outcome);

/// <summary>
/// Reads the two deliveries spec 0087 routes to <see cref="IGitHubRefTarget"/>s (AC-4): a <c>push</c> that deleted a
/// branch, and a <c>pull_request</c> of the actions Orvano acts on. Every field is checked before it is kept.
/// </summary>
internal static partial class RefParser
{
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal) { "opened", "reopened", "synchronize", "closed" };

    /// <summary>Whether a <c>push</c> body says it deleted its ref.</summary>
    public static bool IsDeletion(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True;

    /// <summary>Reads a deleting <c>push</c>: a branch ref, <c>after</c> all zeros and a <c>pushed_at</c> within the age.</summary>
    public static BranchDeletionReading ReadBranchDeletion(JsonElement body, Guid deliveryId, DateTimeOffset receivedAt, TimeSpan maxAge)
    {
        if (!IsDeletion(body))
        {
            return new BranchDeletionReading(null, "invalid");
        }

        var reference = String(body, "ref");
        if (reference is null || !reference.StartsWith("refs/heads/", StringComparison.Ordinal))
        {
            return new BranchDeletionReading(null, "ignored");
        }

        var branch = reference["refs/heads/".Length..];
        var after = String(body, "after");
        if (!GitLinkRules.IsBranch(branch) || after is null || after.Length != 40 || after.Any(c => c != '0'))
        {
            return new BranchDeletionReading(null, "ignored");
        }

        if (!TryRepository(body, out var installationId, out var repositoryId, out var fullName, out var repository))
        {
            return new BranchDeletionReading(null, "ignored");
        }

        if (!TryTime(repository, "pushed_at", out var pushedAt))
        {
            return new BranchDeletionReading(null, "invalid");
        }

        return pushedAt < receivedAt - maxAge
            ? new BranchDeletionReading(null, "stale")
            : new BranchDeletionReading(new GitHubBranchDeleted(deliveryId, installationId, repositoryId, fullName, branch, receivedAt), "branch_deleted");
    }

    /// <summary>Reads a <c>pull_request</c> body; any other action, a broken rule or an old event is ignored.</summary>
    public static PullRequestReading ReadPullRequest(JsonElement body, Guid deliveryId, DateTimeOffset receivedAt, TimeSpan maxAge)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return new PullRequestReading(null, "invalid");
        }

        var action = String(body, "action");
        if (action is null || !Actions.Contains(action))
        {
            return new PullRequestReading(null, "ignored");
        }

        if (!TryRepository(body, out var installationId, out var repositoryId, out var fullName, out _)
            || !body.TryGetProperty("pull_request", out var pull) || pull.ValueKind != JsonValueKind.Object)
        {
            return new PullRequestReading(null, "ignored");
        }

        if (!pull.TryGetProperty("number", out var numberValue) && !body.TryGetProperty("number", out numberValue))
        {
            return new PullRequestReading(null, "invalid");
        }

        if (numberValue.ValueKind != JsonValueKind.Number || !numberValue.TryGetInt32(out var number) || number < 1)
        {
            return new PullRequestReading(null, "invalid");
        }

        if (!pull.TryGetProperty("head", out var head) || head.ValueKind != JsonValueKind.Object
            || !pull.TryGetProperty("base", out var baseRef) || baseRef.ValueKind != JsonValueKind.Object)
        {
            return new PullRequestReading(null, "invalid");
        }

        var headBranch = String(head, "ref");
        var headCommit = String(head, "sha");
        if (headBranch is null || !GitLinkRules.IsBranch(headBranch) || headCommit is null || !CommitPattern().IsMatch(headCommit))
        {
            return new PullRequestReading(null, "invalid");
        }

        if (!baseRef.TryGetProperty("repo", out var baseRepo) || baseRepo.ValueKind != JsonValueKind.Object
            || GitHubSource.PositiveLong(baseRepo, "id") != repositoryId)
        {
            return new PullRequestReading(null, "invalid");
        }

        var fromFork = !head.TryGetProperty("repo", out var headRepo) || headRepo.ValueKind != JsonValueKind.Object
            || GitHubSource.PositiveLong(headRepo, "id") != repositoryId;
        var merged = pull.TryGetProperty("merged", out var mergedValue) && mergedValue.ValueKind == JsonValueKind.True;
        if (!TryTime(pull, "updated_at", out var updatedAt))
        {
            return new PullRequestReading(null, "invalid");
        }

        if (updatedAt < receivedAt - maxAge)
        {
            return new PullRequestReading(null, "stale");
        }

        var pullRequest = new GitHubPullRequest(deliveryId, installationId, repositoryId, fullName, action, number, headBranch, headCommit, fromFork, merged,
            updatedAt, receivedAt);
        return new PullRequestReading(pullRequest, fromFork ? "fork" : "accepted");
    }

    private static bool TryRepository(JsonElement body, out long installationId, out long repositoryId, out string fullName, out JsonElement repository)
    {
        installationId = 0;
        repositoryId = 0;
        fullName = "";
        repository = default;
        long? installation = body.TryGetProperty("installation", out var installationValue) && installationValue.ValueKind == JsonValueKind.Object
            ? GitHubSource.PositiveLong(installationValue, "id") : null;
        if (installation is null || !body.TryGetProperty("repository", out repository) || repository.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var id = GitHubSource.PositiveLong(repository, "id");
        var name = String(repository, "full_name");
        if (id is null || !RepositoryName.TryParse(name, out _, out _))
        {
            return false;
        }

        installationId = installation.Value;
        repositoryId = id.Value;
        fullName = name!;
        return true;
    }

    private static bool TryTime(JsonElement owner, string property, out DateTimeOffset time)
    {
        time = default;
        if (!owner.TryGetProperty(property, out var value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds is > 0 and < 253_402_300_800)
        {
            time = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }

        return value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time);
    }

    private static string? String(JsonElement body, string property) =>
        body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();
}
