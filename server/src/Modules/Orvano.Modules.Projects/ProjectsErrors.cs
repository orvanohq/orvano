using Orvano.Wire.Errors;

namespace Orvano.Modules.Projects;

/// <summary>The Projects module's error codes (spec 0011, "Errors").</summary>
internal static class ProjectsErrors
{
    public static readonly ErrorDefinition MemberNotFound = new("member.not_found", 404, "Member not found",
        "No member has this ID. They may have been removed already.",
        "List the members to find the right ID.",
        "/docs/start/members-and-roles/");

    public static readonly ErrorDefinition LastAdmin = new("member.last_admin", 409, "The last admin can't be removed",
        "The change would leave the organization with no admin, so nothing was changed. The organization always keeps at least one admin.",
        "Make someone else an admin first.",
        "/docs/start/members-and-roles/");

    public static IReadOnlyList<ErrorDefinition> All { get; } = [MemberNotFound, LastAdmin];
}
