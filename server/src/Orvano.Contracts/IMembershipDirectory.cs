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
}

/// <summary>One account's place in one organization.</summary>
/// <param name="MemberId">The member.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="OrganizationName">The organization's name.</param>
/// <param name="OrganizationSlug">The organization's slug.</param>
/// <param name="Role"><c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
public sealed record AccountMembership(MemberId MemberId, OrganizationId OrganizationId, string OrganizationName, string OrganizationSlug, string Role);
