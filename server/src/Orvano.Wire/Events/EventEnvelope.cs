using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>
/// The envelope every delivered event comes in (spec 0008). Every field is always present; <c>resource</c>,
/// <c>organization_id</c>, <c>project_id</c> and <c>actor.id</c> may be <c>null</c>.
/// </summary>
/// <param name="Id">The event's ID.</param>
/// <param name="Type">The event type, such as <c>project.created</c>.</param>
/// <param name="Resource">What the event is about when its type declares a resource noun, such as a table name; else <c>null</c>.</param>
/// <param name="OrganizationId">The organization the event belongs to, when any.</param>
/// <param name="ProjectId">The project the event belongs to, when any.</param>
/// <param name="Actor">Who caused the event.</param>
/// <param name="OccurredAt">When the change happened.</param>
/// <param name="Payload">The payload, whose schema the catalog gives for each type.</param>
public sealed record EventEnvelope(
    EventId Id,
    string Type,
    string? Resource,
    OrganizationId? OrganizationId,
    ProjectId? ProjectId,
    EventActor Actor,
    DateTimeOffset OccurredAt,
    JsonElement Payload);
