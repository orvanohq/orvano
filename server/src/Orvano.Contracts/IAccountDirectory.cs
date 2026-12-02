using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads console accounts for other modules (spec 0011). Implemented by the Auth module, which owns accounts; the
/// Projects module reads it to show who each member is.
/// </summary>
public interface IAccountDirectory
{
    /// <summary>
    /// The accounts with these IDs that exist, each once. An ID with no account is simply missing from the answer.
    /// </summary>
    /// <param name="accountIds">The accounts to read. At most a page's worth.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<AccountId, AccountSummary>> GetManyAsync(IReadOnlyCollection<AccountId> accountIds, CancellationToken cancellationToken);

    /// <summary>One account, or <see langword="null"/> when it does not exist (never made, or deleted after a removal).</summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AccountSummary?> GetAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Every account waiting to become a member: it holds a <see cref="AccountSummary.PendingRole"/>. The Projects
    /// startup repair adds the member for each one that has none.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<AccountId>> ListPendingAsync(CancellationToken cancellationToken);
}

/// <summary>Who an account is, and when it was last active.</summary>
/// <param name="Id">The account.</param>
/// <param name="Email">Its email, as typed.</param>
/// <param name="Name">The person's name.</param>
/// <param name="LastSeenAt">The newest last use of any of its sessions, or <see langword="null"/> with no session.</param>
/// <param name="PendingRole">
/// The role the account is waiting to join with (<c>admin</c>, <c>developer</c> or <c>viewer</c>), set by an accepted
/// invitation or the claim and cleared once it is a member; <see langword="null"/> otherwise.
/// </param>
public sealed record AccountSummary(AccountId Id, string Email, string Name, DateTimeOffset? LastSeenAt, string? PendingRole);
