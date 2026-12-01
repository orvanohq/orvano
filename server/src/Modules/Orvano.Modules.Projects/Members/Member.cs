using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>A member's role in its organization. Feature 13 enforces what each one may do.</summary>
internal enum MemberRole
{
    Admin,
    Developer,
    Viewer,
}

/// <summary>The stored and wire names of <see cref="MemberRole"/>.</summary>
internal static class MemberRoles
{
    public const string Admin = "admin";
    public const string Developer = "developer";
    public const string Viewer = "viewer";

    public static string ToName(this MemberRole role) => role switch
    {
        MemberRole.Admin => Admin,
        MemberRole.Developer => Developer,
        MemberRole.Viewer => Viewer,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    public static MemberRole FromName(string name) => name switch
    {
        Admin => MemberRole.Admin,
        Developer => MemberRole.Developer,
        Viewer => MemberRole.Viewer,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown role."),
    };
}

/// <summary>
/// One account's membership of one organization (spec 0010, "Data model"). The account is referenced by ID only: it
/// lives in the Auth module. An account holds at most one membership per organization.
/// </summary>
internal sealed class Member
{
    private Member(MemberId id, OrganizationId organizationId, AccountId accountId, MemberRole role, DateTimeOffset createdAt)
    {
        Id = id;
        OrganizationId = organizationId;
        AccountId = accountId;
        Role = role;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public MemberId Id { get; private set; }

    public OrganizationId OrganizationId { get; private set; }

    public AccountId AccountId { get; private set; }

    public MemberRole Role { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Member Create(OrganizationId organizationId, AccountId accountId, MemberRole role, DateTimeOffset now) =>
        new(MemberId.New(), organizationId, accountId, role, now);
}
