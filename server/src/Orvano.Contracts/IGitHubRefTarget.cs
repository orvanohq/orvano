using System.Data.Common;

namespace Orvano.Contracts;

/// <summary>
/// What a module implements to receive branch deletions and pull request events (spec 0087, AC-4): the GitHub module
/// calls every registered target in the transaction that records the delivery, after the signature, the delivery ID
/// and the event's age checked out, exactly as it calls <see cref="IGitHubPushTarget"/>. A target that throws rolls the
/// whole delivery back. A target only queues work; it changes nothing in the delivery's transaction.
/// </summary>
public interface IGitHubRefTarget
{
    /// <summary>Queues work for a deleted branch and answers how many jobs it queued.</summary>
    Task<int> BranchDeletedAsync(DbConnection connection, DbTransaction transaction, GitHubBranchDeleted deletion, CancellationToken cancellationToken);

    /// <summary>Queues work for a pull request event and answers how many jobs it queued.</summary>
    Task<int> PullRequestAsync(DbConnection connection, DbTransaction transaction, GitHubPullRequest pullRequest, CancellationToken cancellationToken);
}

/// <summary>A verified push that deleted a branch.</summary>
/// <param name="DeliveryId">GitHub's delivery ID.</param>
/// <param name="InstallationId">The App's installation that sent it.</param>
/// <param name="RepositoryId">GitHub's repository ID.</param>
/// <param name="Repository">The repository's <c>owner/name</c> at the push.</param>
/// <param name="Branch">The deleted branch, without <c>refs/heads/</c>.</param>
/// <param name="ReceivedAt">When the delivery was recorded.</param>
public sealed record GitHubBranchDeleted(Guid DeliveryId, long InstallationId, long RepositoryId, string Repository, string Branch, DateTimeOffset ReceivedAt);

/// <summary>A verified <c>pull_request</c> event of one of the actions Orvano acts on.</summary>
/// <param name="DeliveryId">GitHub's delivery ID.</param>
/// <param name="InstallationId">The App's installation that sent it.</param>
/// <param name="RepositoryId">GitHub's repository ID (the base repository).</param>
/// <param name="Repository">The base repository's <c>owner/name</c>.</param>
/// <param name="Action"><c>opened</c>, <c>reopened</c>, <c>synchronize</c> or <c>closed</c>.</param>
/// <param name="Number">The pull request's number, 1 or more.</param>
/// <param name="HeadBranch">The head branch's name (<c>pull_request.head.ref</c>).</param>
/// <param name="HeadCommit">The head commit, 40 lowercase hex characters.</param>
/// <param name="FromFork">True when the head repository is missing or is not the base repository.</param>
/// <param name="Merged">Whether a closed pull request was merged.</param>
/// <param name="UpdatedAt">The pull request's <c>updated_at</c>, which orders its events.</param>
/// <param name="ReceivedAt">When the delivery was recorded.</param>
public sealed record GitHubPullRequest(
    Guid DeliveryId,
    long InstallationId,
    long RepositoryId,
    string Repository,
    string Action,
    int Number,
    string HeadBranch,
    string HeadCommit,
    bool FromFork,
    bool Merged,
    DateTimeOffset UpdatedAt,
    DateTimeOffset ReceivedAt)
{
    /// <summary>Whether the action leaves the pull request open.</summary>
    public bool IsOpen => Action != "closed";
}

/// <summary>
/// Writes Orvano's own comment on a pull request through the instance's GitHub App (spec 0087, AC-12), with an
/// installation token narrowed to the one repository and <c>pull_requests: write</c>, revoked after the call. Throws
/// <see cref="GitHubSourceException"/> for every refusal.
/// </summary>
public interface IGitHubPullRequests
{
    /// <summary>
    /// Edits the comment <paramref name="commentId"/> to <paramref name="body"/>, or creates a new comment on pull request
    /// <paramref name="number"/> when <paramref name="commentId"/> is null or GitHub no longer has it. Answers the
    /// comment's ID.
    /// </summary>
    Task<long> UpsertCommentAsync(GitHubRepositoryRef repository, int number, long? commentId, string body, CancellationToken cancellationToken);
}
