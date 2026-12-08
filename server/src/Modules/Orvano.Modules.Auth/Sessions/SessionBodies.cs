using Orvano.Contracts;
using Orvano.Modules.Auth.Domain;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>A console session: who is signed in, for how long, in which organization, and the CSRF token for changes.</summary>
/// <param name="Session">The session's times.</param>
/// <param name="Account">The signed in account.</param>
/// <param name="Organization">The account's organization, or <see langword="null"/> while first run setup is finishing.</param>
/// <param name="Role">The account's role in it: <c>admin</c>, <c>developer</c> or <c>viewer</c>; <see langword="null"/> with no organization.</param>
/// <param name="Access">
/// <c>member</c> when the account belongs to the organization; <c>pending</c> while it waits to become a member (right
/// after the claim or an accepted invitation); <c>none</c> when it was removed and has no access left (spec 0011).
/// </param>
/// <param name="CsrfToken">Send it as <c>Orvano-Csrf</c> on every change. <see langword="null"/> in a dry run and for a CLI login, which sends no cookie.</param>
internal sealed record SessionBody(SessionTimes Session, SessionAccount Account, SessionOrganization? Organization, string? Role, string Access, string? CsrfToken)
{
    public const string AccessMember = "member";
    public const string AccessPending = "pending";
    public const string AccessNone = "none";

    public static SessionBody From(AccountSessionId sessionId, DateTimeOffset createdAt, DateTimeOffset lastSeenAt, DateTimeOffset expiresAt, TimeSpan idleTimeout,
        SessionAccount account, AccountMembership? membership, string? pendingRole, string? csrfToken, string kind = AccountSessionKinds.Console)
    {
        var idle = lastSeenAt + idleTimeout;
        return new SessionBody(
            new SessionTimes(sessionId, kind, createdAt, lastSeenAt, idle < expiresAt ? idle : expiresAt, expiresAt),
            account,
            membership is null ? null : new SessionOrganization(membership.OrganizationId, membership.OrganizationName, membership.OrganizationSlug),
            membership?.Role,
            membership is not null ? AccessMember : pendingRole is not null ? AccessPending : AccessNone,
            csrfToken);
    }
}

/// <summary>When a session started, was last used, and ends.</summary>
/// <param name="Id">The session.</param>
/// <param name="Kind"><c>console</c> for a console session, <c>cli</c> for a CLI login (spec 0031).</param>
/// <param name="CreatedAt">When it started.</param>
/// <param name="LastSeenAt">When it was last used, written at most every 5 minutes.</param>
/// <param name="IdleExpiresAt">When it ends if it is not used again.</param>
/// <param name="ExpiresAt">When it ends however much it is used.</param>
internal sealed record SessionTimes(AccountSessionId Id, string Kind, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, DateTimeOffset IdleExpiresAt, DateTimeOffset ExpiresAt);

/// <summary>The signed in account.</summary>
/// <param name="Id">The account.</param>
/// <param name="Email">Its email, as typed.</param>
/// <param name="Name">The person's name.</param>
/// <param name="CreatedAt">When the account was made.</param>
internal sealed record SessionAccount(AccountId Id, string Email, string Name, DateTimeOffset CreatedAt)
{
    public static SessionAccount From(Account account) => new(account.Id, account.Email, account.Name, account.CreatedAt);
}

/// <summary>The account's organization.</summary>
/// <param name="Id">The organization.</param>
/// <param name="Name">Its name.</param>
/// <param name="Slug">Its slug.</param>
internal sealed record SessionOrganization(OrganizationId Id, string Name, string Slug);

/// <summary>A console account.</summary>
/// <param name="Id">The account.</param>
/// <param name="Email">Its email, as typed.</param>
/// <param name="Name">The person's name.</param>
/// <param name="CreatedAt">When the account was made.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="PasswordChangedAt">When its password was last set.</param>
internal sealed record AccountBody(AccountId Id, string Email, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset PasswordChangedAt)
{
    public static AccountBody From(Account account) =>
        new(account.Id, account.Email, account.Name, account.CreatedAt, account.UpdatedAt, account.PasswordChangedAt);
}
