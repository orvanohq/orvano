using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>The payload of the <c>project.created</c> event.</summary>
/// <param name="ProjectId">The new project.</param>
/// <param name="OrganizationId">The organization it belongs to.</param>
/// <param name="Name">The project's name, trimmed.</param>
public sealed record ProjectCreated(ProjectId ProjectId, OrganizationId OrganizationId, string Name)
{
    /// <summary>The event type and audit action: <c>project.created</c>.</summary>
    public const string Type = "project.created";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ProjectCreated> Definition { get; } = new(
        Type,
        "A project was created",
        "Sent once, when a new project and its database schema exist.",
        OrvanoJsonContext.Default.ProjectCreated);
}
