using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The project, platform and signing key events of spec 0012 ("Events"). project.created lives in ProjectCreated.cs (spec 0005).

/// <summary>The payload of the <c>project.renamed</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="OrganizationId">The organization it belongs to.</param>
/// <param name="Name">The new name.</param>
/// <param name="PreviousName">The name before.</param>
public sealed record ProjectRenamed(ProjectId ProjectId, OrganizationId OrganizationId, string Name, string PreviousName)
{
    /// <summary>The event type and audit action: <c>project.renamed</c>.</summary>
    public const string Type = "project.renamed";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ProjectRenamed> Definition { get; } = new(
        Type,
        "A project was renamed",
        "Sent when a developer or admin gives a project a new name. The ID never changes.",
        OrvanoJsonContext.Default.ProjectRenamed);
}

/// <summary>The payload of the <c>project.deleted</c> event.</summary>
/// <param name="ProjectId">The project, now gone.</param>
/// <param name="OrganizationId">The organization it belonged to.</param>
/// <param name="Name">Its name.</param>
public sealed record ProjectDeleted(ProjectId ProjectId, OrganizationId OrganizationId, string Name)
{
    /// <summary>The event type and audit action: <c>project.deleted</c>.</summary>
    public const string Type = "project.deleted";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ProjectDeleted> Definition { get; } = new(
        Type,
        "A project was deleted",
        "Sent once, when a project, its platforms, its database schema, its roles and its data key are gone for good. Every module removes its own rows for the project when this arrives.",
        OrvanoJsonContext.Default.ProjectDeleted);
}

/// <summary>The payload of the <c>platform.created</c> event.</summary>
/// <param name="PlatformId">The new platform.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Type"><c>web</c>, <c>ios</c> or <c>android</c>.</param>
/// <param name="Name">Its name.</param>
/// <param name="Identifier">The web origin, bundle id or package name, in its normal form.</param>
public sealed record PlatformCreated(PlatformId PlatformId, ProjectId ProjectId, string Type, string Name, string Identifier)
{
    /// <summary>The event type and audit action: <c>platform.created</c>.</summary>
    public const string EventType = "platform.created";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<PlatformCreated> Definition { get; } = new(
        EventType,
        "A platform was registered",
        "Sent when a developer or admin registers a web origin, an iOS bundle id or an Android package name on a project.",
        OrvanoJsonContext.Default.PlatformCreated);
}

/// <summary>The payload of the <c>platform.updated</c> event.</summary>
/// <param name="PlatformId">The platform.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Type"><c>web</c>, <c>ios</c> or <c>android</c>; it never changes.</param>
/// <param name="Name">Its name after the change.</param>
/// <param name="Identifier">Its identifier after the change.</param>
public sealed record PlatformUpdated(PlatformId PlatformId, ProjectId ProjectId, string Type, string Name, string Identifier)
{
    /// <summary>The event type and audit action: <c>platform.updated</c>.</summary>
    public const string EventType = "platform.updated";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<PlatformUpdated> Definition { get; } = new(
        EventType,
        "A platform was changed",
        "Sent when a platform's name or identifier changes.",
        OrvanoJsonContext.Default.PlatformUpdated);
}

/// <summary>The payload of the <c>platform.deleted</c> event.</summary>
/// <param name="PlatformId">The platform, now gone.</param>
/// <param name="ProjectId">The project it belonged to.</param>
/// <param name="Type"><c>web</c>, <c>ios</c> or <c>android</c>.</param>
/// <param name="Identifier">Its identifier.</param>
public sealed record PlatformDeleted(PlatformId PlatformId, ProjectId ProjectId, string Type, string Identifier)
{
    /// <summary>The event type and audit action: <c>platform.deleted</c>.</summary>
    public const string EventType = "platform.deleted";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<PlatformDeleted> Definition { get; } = new(
        EventType,
        "A platform was removed",
        "Sent when a developer or admin removes a platform. Deleting a whole project sends only `project.deleted`.",
        OrvanoJsonContext.Default.PlatformDeleted);
}

/// <summary>The payload of the <c>signing_key.created</c> event. It never carries key material.</summary>
/// <param name="SigningKeyId">The key; its text is the key's <c>kid</c>.</param>
/// <param name="ProjectId">The project it signs for.</param>
/// <param name="Algorithm">Always <c>ES256</c>.</param>
public sealed record SigningKeyCreated(SigningKeyId SigningKeyId, ProjectId ProjectId, string Algorithm)
{
    /// <summary>The event type and audit action: <c>signing_key.created</c>.</summary>
    public const string Type = "signing_key.created";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SigningKeyCreated> Definition { get; } = new(
        Type,
        "A project's signing key was made",
        "Sent when a project gets a new ES256 key for signing tokens: a moment after `project.created`, on each rotation, and when a session start finds the project without a current key.",
        OrvanoJsonContext.Default.SigningKeyCreated);
}

/// <summary>The payload of the <c>signing_key.deleted</c> event.</summary>
/// <param name="SigningKeyId">The key, now gone.</param>
/// <param name="ProjectId">The project it signed for.</param>
public sealed record SigningKeyDeleted(SigningKeyId SigningKeyId, ProjectId ProjectId)
{
    /// <summary>The event type and audit action: <c>signing_key.deleted</c>.</summary>
    public const string Type = "signing_key.deleted";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SigningKeyDeleted> Definition { get; } = new(
        Type,
        "A project's signing key was removed",
        "Sent when a retired key is removed by the hourly trim (spec 0016), and after a project is deleted, when the Auth module has removed the project's signing keys.",
        OrvanoJsonContext.Default.SigningKeyDeleted);
}
