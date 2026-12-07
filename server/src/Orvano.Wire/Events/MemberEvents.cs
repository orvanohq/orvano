using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The member and invitation events of spec 0011 ("Events"). No payload carries an email, a password or a token.

/// <summary>The payload of the <c>member.role_changed</c> event.</summary>
/// <param name="MemberId">The member.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="AccountId">The member's account.</param>
/// <param name="From">The role before: <c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="To">The role after.</param>
public sealed record MemberRoleChanged(MemberId MemberId, OrganizationId OrganizationId, AccountId AccountId, string From, string To)
{
    /// <summary>The event type and audit action: <c>member.role_changed</c>.</summary>
    public const string Type = "member.role_changed";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<MemberRoleChanged> Definition { get; } = new(
        Type,
        "A member's role changed",
        "Sent when an admin changes a member's role. It applies from the member's next request. Moving someone off `admin` also revokes the invitations they created.",
        OrvanoJsonContext.Default.MemberRoleChanged);
}

/// <summary>The payload of the <c>member.removed</c> event.</summary>
/// <param name="MemberId">The member that was removed.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="AccountId">The member's account, deleted right after.</param>
/// <param name="Role">The role they held.</param>
public sealed record MemberRemoved(MemberId MemberId, OrganizationId OrganizationId, AccountId AccountId, string Role)
{
    /// <summary>The event type and audit action: <c>member.removed</c>.</summary>
    public const string Type = "member.removed";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<MemberRemoved> Definition { get; } = new(
        Type,
        "A member was removed",
        "Sent when an admin removes a member. Their access ends at once, and their account, sessions and invitations are deleted right after (`account.deleted`).",
        OrvanoJsonContext.Default.MemberRemoved);
}

/// <summary>The payload of the <c>invitation.created</c> event.</summary>
/// <param name="InvitationId">The invitation.</param>
/// <param name="Role">The role it grants: <c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="Replaced">Whether it replaced an earlier invitation for the same email, whose link stopped working.</param>
/// <param name="Emailed">Whether an email with the link was queued (spec 0024). Queued, not delivered: the invitation's
/// <c>email</c> says whether it was sent.</param>
public sealed record InvitationCreated(InvitationId InvitationId, string Role, bool Replaced, bool Emailed)
{
    /// <summary>The event type and audit action: <c>invitation.created</c>.</summary>
    public const string Type = "invitation.created";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<InvitationCreated> Definition { get; } = new(
        Type,
        "Someone was invited",
        "Sent when an admin invites an email with a role, or invites the same email again (`replaced: true`, same ID, a new link). `emailed` says whether an email with the link was queued.",
        OrvanoJsonContext.Default.InvitationCreated);
}

/// <summary>The payload of the <c>invitation.revoked</c> event.</summary>
/// <param name="InvitationId">The invitation.</param>
/// <param name="Reason"><c>admin</c> (revoked by an admin), <c>inviter_removed</c> or <c>inviter_demoted</c>.</param>
public sealed record InvitationRevoked(InvitationId InvitationId, string Reason)
{
    /// <summary>The event type and audit action: <c>invitation.revoked</c>.</summary>
    public const string Type = "invitation.revoked";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<InvitationRevoked> Definition { get; } = new(
        Type,
        "An invitation was revoked",
        "Sent when an invitation is deleted before it is used: by an admin, or because the admin who created it was removed or is no longer an admin.",
        OrvanoJsonContext.Default.InvitationRevoked);
}

/// <summary>The payload of the <c>invitation.accepted</c> event.</summary>
/// <param name="InvitationId">The invitation, deleted by the accept.</param>
/// <param name="AccountId">The new account.</param>
/// <param name="Role">The role the account joins with.</param>
public sealed record InvitationAccepted(InvitationId InvitationId, AccountId AccountId, string Role)
{
    /// <summary>The event type and audit action: <c>invitation.accepted</c>.</summary>
    public const string Type = "invitation.accepted";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<InvitationAccepted> Definition { get; } = new(
        Type,
        "Someone accepted an invitation",
        "Sent when an invited person sets their name and password: their account exists, and they become a member with the invited role right after (`member.added`).",
        OrvanoJsonContext.Default.InvitationAccepted);
}

/// <summary>The payload of the <c>account.deleted</c> event.</summary>
/// <param name="AccountId">The deleted account.</param>
/// <param name="SessionsEnded">How many of its sessions were ended with it.</param>
public sealed record AccountDeleted(AccountId AccountId, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>account.deleted</c>.</summary>
    public const string Type = "account.deleted";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountDeleted> Definition { get; } = new(
        Type,
        "A console account was deleted",
        "Sent when the account of a removed member is deleted, with its sessions and the invitations it created.",
        OrvanoJsonContext.Default.AccountDeleted);
}
