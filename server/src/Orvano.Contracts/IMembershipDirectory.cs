using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads which organization an account belongs to, and with which role (spec 0010). Implemented by the Projects
/// module, which owns members; the Auth module reads it to fill the session and the caller's organization.
/// </summary>
public interface IMembershipDirectory
{
    /// <summary>
    /// The account's membership, or <see langword="null"/> when it belongs to no organization yet (right after the
    /// claim, before the organization exists).
    /// </summary>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AccountMembership?> FindByAccountAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>
    /// The account's membership, held in the caller's transaction (spec 0101, AC-7): until it ends, a removal or a role
    /// change of this member waits. <see langword="null"/>, and nothing held, when the account belongs to no organization.
    /// </summary>
    /// <param name="connection">The open connection of the caller's transaction.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="accountId">The account.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AccountMembership?> HoldByAccountAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken);

    /// <summary>
    /// The first <paramref name="limit"/> admin accounts of an organization, by account ID, and how many it has in all
    /// (spec 0058, AC-14).
    /// </summary>
    /// <param name="organizationId">The organization.</param>
    /// <param name="limit">The most accounts to answer, 1 or more.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<(IReadOnlyList<AccountId> Accounts, int Total)> ListAdminAccountsAsync(OrganizationId organizationId, int limit, CancellationToken cancellationToken);
}

/// <summary>One account's place in one organization.</summary>
/// <param name="MemberId">The member.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="OrganizationName">The organization's name.</param>
/// <param name="OrganizationSlug">The organization's slug.</param>
/// <param name="Role"><c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
public sealed record AccountMembership(MemberId MemberId, OrganizationId OrganizationId, string OrganizationName, string OrganizationSlug, string Role);
