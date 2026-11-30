using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>
/// The envelope every delivered event comes in. Nothing writes or reads it yet: it exists so the event catalog can
/// describe it, and the event pipeline (feature 10) may add to it, such as the actor.
/// </summary>
/// <param name="Id">The event's ID.</param>
/// <param name="Type">The event type, such as <c>project.created</c>.</param>
/// <param name="OrganizationId">The organization the event belongs to, when any.</param>
/// <param name="ProjectId">The project the event belongs to, when any.</param>
/// <param name="OccurredAt">When the change happened.</param>
/// <param name="Payload">The payload, whose schema the catalog gives for each type.</param>
public sealed record EventEnvelope(EventId Id, string Type, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset OccurredAt, JsonElement Payload);
