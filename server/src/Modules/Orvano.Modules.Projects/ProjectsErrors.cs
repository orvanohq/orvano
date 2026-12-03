using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Projects;

/// <summary>The Projects module's error codes (specs 0011, 0012 and 0013, "Errors").</summary>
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

    private const string ProjectsDocs = "/docs/start/projects-and-platforms/";

    public static readonly ErrorDefinition ProjectNotFound = new("project.not_found", 404, "Project not found",
        "No project of your organization has this ID. It may have been deleted.",
        "List the projects to find the right ID.",
        ProjectsDocs);

    public static readonly ErrorDefinition ProjectNameTaken = new("project.name_taken", 409, "A project already has this name",
        "Another project of the organization already has this name, ignoring case, so nothing was changed.",
        "Pick another name. Names are compared ignoring case.",
        ProjectsDocs);

    public static readonly ErrorDefinition ProjectRequired = new("project.required", 400, "This call needs a project",
        "The call acts in one project, and the request named none.",
        "Send the project's ID in the `Orvano-Project` header.",
        ProjectsDocs);

    public static readonly ErrorDefinition ProjectBusy = new("project.busy", 409, "The project is in use",
        "The project could not be deleted, because other work held it longer than the server waits. Nothing was changed.",
        "Something is still running in this project. Try again in a moment.",
        ProjectsDocs);

    public static readonly ErrorDefinition PlatformNotFound = new("platform.not_found", 404, "Platform not found",
        "The project in `Orvano-Project` has no platform with this ID.",
        "List the project's platforms to find the right ID.",
        ProjectsDocs);

    public static readonly ErrorDefinition PlatformIdentifierTaken = new("platform.identifier_taken", 409, "This platform is already registered",
        "The project already has a platform of this type with this identifier, ignoring case, so nothing was changed.",
        "The project already has a platform of this type with this identifier.",
        ProjectsDocs);

    public static readonly ErrorDefinition PlatformLimitReached = new("platform.limit_reached", 409, "Too many platforms",
        "The project holds as many platforms as the instance allows (`Projects:MaxPlatformsPerProject`). The `detail` names the limit.",
        "Remove a platform you no longer use.",
        ProjectsDocs);

    private const string KeysDocs = "/docs/start/api-keys/";

    public static readonly ErrorDefinition ApiKeyNotFound = new("api_key.not_found", 404, "API key not found",
        "The project in `Orvano-Project` has no key with this ID.",
        "List the project's keys to find the right ID. A key ID starts with key_, never ork_.",
        KeysDocs);

    public static readonly ErrorDefinition ApiKeyLimitReached = new("api_key.limit_reached", 409, "Too many API keys",
        "The project holds as many live keys as the instance allows (`Projects:MaxApiKeysPerProject`). Revoked and expired keys do not count. The `detail` names the limit.",
        "Revoke a key you no longer use.",
        KeysDocs);

    public static readonly ErrorDefinition ApiKeyNotLive = new("api_key.not_live", 409, "This key is revoked or expired",
        "A revoked or expired key cannot be renamed or rolled.",
        "Create a new key instead.",
        KeysDocs);

    public static readonly ErrorDefinition ApiKeyAlreadyRolled = new("api_key.already_rolled", 409, "This key was already rolled",
        "A key is rolled at most once. Its `rolled_to_id` names the key that replaced it.",
        "Roll the key that replaced it; rolled_to_id names it.",
        KeysDocs);

    // Set by the key stage and declared by the marks in Infrastructure; registered here (spec 0013).
    public static readonly ErrorDefinition ApiKeyInvalid = CredentialErrors.ApiKeyInvalid;

    public static readonly ErrorDefinition ApiKeyRevoked = CredentialErrors.ApiKeyRevoked;

    public static readonly ErrorDefinition ApiKeyExpired = CredentialErrors.ApiKeyExpired;

    public static readonly ErrorDefinition ApiKeyLookupsLimited = CredentialErrors.ApiKeyLookupsLimited;

    public static readonly ErrorDefinition ProjectMismatch = CredentialErrors.ProjectMismatch;

    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [MemberNotFound, LastAdmin, ProjectNotFound, ProjectNameTaken, ProjectRequired, ProjectBusy, PlatformNotFound, PlatformIdentifierTaken, PlatformLimitReached,
            ApiKeyNotFound, ApiKeyLimitReached, ApiKeyNotLive, ApiKeyAlreadyRolled, ApiKeyInvalid, ApiKeyRevoked, ApiKeyExpired, ApiKeyLookupsLimited, ProjectMismatch];
}
