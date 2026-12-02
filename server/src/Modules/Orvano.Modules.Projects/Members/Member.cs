using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>A member's role in its organization. The <c>Authorize</c> stage enforces what each one may do (spec 0011).</summary>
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

    public static bool TryFromName(string? name, out MemberRole role)
    {
        (var found, role) = name switch
        {
            Admin => (true, MemberRole.Admin),
            Developer => (true, MemberRole.Developer),
            Viewer => (true, MemberRole.Viewer),
            _ => (false, MemberRole.Viewer),
        };
        return found;
    }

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
    private Member(MemberId id, OrganizationId organizationId, AccountId accountId, MemberRole role, DateTimeOffset createdAt, DateTimeOffset updatedAt)
    {
        Id = id;
        OrganizationId = organizationId;
        AccountId = accountId;
        Role = role;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public MemberId Id { get; private set; }

    public OrganizationId OrganizationId { get; private set; }

    public AccountId AccountId { get; private set; }

    public MemberRole Role { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Member Create(OrganizationId organizationId, AccountId accountId, MemberRole role, DateTimeOffset now) =>
        new(MemberId.New(), organizationId, accountId, role, now, now);

    /// <summary>Rebuilds a stored member.</summary>
    public static Member FromDatabase(MemberId id, OrganizationId organizationId, AccountId accountId, MemberRole role, DateTimeOffset createdAt, DateTimeOffset updatedAt) =>
        new(id, organizationId, accountId, role, createdAt, updatedAt);

    /// <summary>
    /// The last admin rule (spec 0011, AC-11): taking this member off <c>admin</c>, by a role change
    /// (<paramref name="to"/>) or by removal (<see langword="null"/>), must leave the organization another admin.
    /// <paramref name="admins"/> is counted under the organization row lock.
    /// </summary>
    public bool WouldLeaveNoAdmin(MemberRole? to, int admins) => Role == MemberRole.Admin && to != MemberRole.Admin && admins <= 1;

    /// <summary>A new role. Answers <see langword="false"/> when it is the role the member holds already.</summary>
    public bool ChangeRole(MemberRole role, DateTimeOffset now)
    {
        if (role == Role)
        {
            return false;
        }

        Role = role;
        UpdatedAt = now;
        return true;
    }
}
