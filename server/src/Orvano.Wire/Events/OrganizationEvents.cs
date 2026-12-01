using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>The payload of the <c>organization.created</c> event.</summary>
/// <param name="OrganizationId">The new organization.</param>
/// <param name="Name">Its name, trimmed.</param>
/// <param name="Slug">Its slug, derived from the name.</param>
public sealed record OrganizationCreated(OrganizationId OrganizationId, string Name, string Slug)
{
    /// <summary>The event type and audit action: <c>organization.created</c>.</summary>
    public const string Type = "organization.created";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<OrganizationCreated> Definition { get; } = new(
        Type,
        "An organization was created",
        "Sent when an organization exists. Version 1 has one, made right after the instance is claimed.",
        OrvanoJsonContext.Default.OrganizationCreated);
}

/// <summary>The payload of the <c>member.added</c> event.</summary>
/// <param name="MemberId">The new member.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="AccountId">The account that became a member.</param>
/// <param name="Role"><c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
public sealed record MemberAdded(MemberId MemberId, OrganizationId OrganizationId, AccountId AccountId, string Role)
{
    /// <summary>The event type and audit action: <c>member.added</c>.</summary>
    public const string Type = "member.added";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<MemberAdded> Definition { get; } = new(
        Type,
        "A member was added to an organization",
        "Sent when an account joins an organization with a role. The account that claims the instance joins as `admin`.",
        OrvanoJsonContext.Default.MemberAdded);
}
