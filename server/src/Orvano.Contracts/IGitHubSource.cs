using System.Data.Common;

namespace Orvano.Contracts;

/// <summary>
/// Reads source from GitHub through the instance's GitHub App (spec 0066, AC-1, AC-11). Every call asks GitHub with a
/// short lived installation token narrowed to one repository and the least permission the call needs, revoked when the
/// call ends; no token ever leaves the GitHub module. Throws <see cref="GitHubSourceException"/> for every refusal.
/// </summary>
public interface IGitHubSource
{
    /// <summary>
    /// The repository <paramref name="fullName"/> (<c>owner/name</c>) as the App sees it: its installation, ID and
    /// canonical full name. <see cref="GitHubSourceFailure.NotFound"/> when the App is not installed on it, does not have
    /// it selected, or it does not exist (or moved).
    /// </summary>
    Task<GitHubRepositoryRef> FindRepositoryAsync(string fullName, CancellationToken cancellationToken);

    /// <summary>
    /// The head commit of <paramref name="branch"/> (40 lowercase hex characters), or null when the branch does not exist
    /// or the repository is empty.
    /// </summary>
    Task<string?> ResolveHeadAsync(GitHubRepositoryRef repository, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// Streams the gzip tar archive of <paramref name="commit"/> into <paramref name="output"/>, stopping with
    /// <see cref="GitHubSourceFailure.TooLarge"/> past <paramref name="maxBytes"/>. Answers the bytes written.
    /// </summary>
    Task<long> DownloadArchiveAsync(GitHubRepositoryRef repository, string commit, Stream output, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>A repository as the App sees it.</summary>
/// <param name="InstallationId">The App's installation that holds it.</param>
/// <param name="RepositoryId">GitHub's repository ID, which survives renames.</param>
/// <param name="FullName">Its <c>owner/name</c> as GitHub gives it.</param>
public sealed record GitHubRepositoryRef(long InstallationId, long RepositoryId, string FullName);

/// <summary>Why a call to GitHub was refused.</summary>
public enum GitHubSourceFailure
{
    /// <summary>The instance has no GitHub App.</summary>
    NotConfigured = 1,

    /// <summary>GitHub answered <c>404</c>: no such repository, commit or installation, or the App cannot see it.</summary>
    NotFound,

    /// <summary>GitHub refused the App (<c>401</c> with an installation token, <c>403</c> without a rate limit, a token request <c>422</c>).</summary>
    Forbidden,

    /// <summary>GitHub's rate limit; <see cref="GitHubSourceException.RetryAfter"/> says how long to wait.</summary>
    RateLimited,

    /// <summary>GitHub failed, timed out, refused the connection, or answered in a shape Orvano does not expect; worth trying again.</summary>
    Unavailable,

    /// <summary>The archive passed the cap the caller set.</summary>
    TooLarge,
}

/// <summary>A refused call to GitHub. Its message names no token, key, URL query or body.</summary>
public sealed class GitHubSourceException : Exception
{
    /// <summary>An <see cref="GitHubSourceFailure.Unavailable"/> refusal with no message.</summary>
    public GitHubSourceException()
    {
    }

    /// <summary>An <see cref="GitHubSourceFailure.Unavailable"/> refusal.</summary>
    public GitHubSourceException(string message)
        : base(message)
    {
    }

    /// <summary>An <see cref="GitHubSourceFailure.Unavailable"/> refusal caused by <paramref name="innerException"/>.</summary>
    public GitHubSourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>A refusal for <paramref name="failure"/>; <paramref name="retryAfter"/> with a rate limit.</summary>
    public GitHubSourceException(GitHubSourceFailure failure, string message, TimeSpan? retryAfter = null)
        : base(message)
    {
        Failure = failure;
        RetryAfter = retryAfter;
    }

    /// <summary>Why.</summary>
    public GitHubSourceFailure Failure { get; } = GitHubSourceFailure.Unavailable;

    /// <summary>For <see cref="GitHubSourceFailure.RateLimited"/>, the wait GitHub asked for, 1 to 3,600 seconds.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Whether trying again later may succeed: an outage, a timeout or a rate limit.</summary>
    public bool IsTransient => Failure is GitHubSourceFailure.Unavailable or GitHubSourceFailure.RateLimited;
}

/// <summary>
/// What a module implements to receive pushes (spec 0066, AC-7): the GitHub module calls every registered target in
/// the transaction that records the delivery, after the signature, the delivery ID and the push's age checked out.
/// A target that throws rolls the whole delivery back, so GitHub's redelivery is acted on.
/// </summary>
public interface IGitHubPushTarget
{
    /// <summary>Queues work for <paramref name="push"/> in the caller's transaction and answers how many jobs it queued.</summary>
    Task<int> QueueAsync(DbConnection connection, DbTransaction transaction, GitHubPush push, CancellationToken cancellationToken);
}

/// <summary>A verified push to a branch.</summary>
/// <param name="DeliveryId">GitHub's delivery ID.</param>
/// <param name="InstallationId">The App's installation that sent it.</param>
/// <param name="RepositoryId">GitHub's repository ID.</param>
/// <param name="Repository">The repository's <c>owner/name</c> at the push.</param>
/// <param name="Branch">The branch, without <c>refs/heads/</c>.</param>
/// <param name="Commit">The pushed head commit, 40 lowercase hex characters.</param>
/// <param name="ReceivedAt">When the delivery was recorded: one clock read for the delivery and everything queued from it.</param>
/// <param name="ChangedPaths">Every path the push's commits added, changed or removed, or null when unknown (AC-7).</param>
public sealed record GitHubPush(
    Guid DeliveryId,
    long InstallationId,
    long RepositoryId,
    string Repository,
    string Branch,
    string Commit,
    DateTimeOffset ReceivedAt,
    IReadOnlySet<string>? ChangedPaths)
{
    /// <summary>
    /// Whether the push touches <paramref name="folder"/> (empty for the repository root, which every push touches): a
    /// changed path equal to the folder or under it. Unknown changed paths count as touching it. Paths compare ordinally.
    /// </summary>
    public bool Touches(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Length == 0 || ChangedPaths is null)
        {
            return true;
        }

        var prefix = folder + "/";
        return ChangedPaths.Any(path => path == folder || path.StartsWith(prefix, StringComparison.Ordinal));
    }
}
