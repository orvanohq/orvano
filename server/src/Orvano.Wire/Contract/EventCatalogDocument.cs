using System.Text.Json;

namespace Orvano.Wire.Contract;

/// <summary>The event catalog: <c>contract/events.yaml</c> and <c>GET /v1/contract/events</c> (spec 0007).</summary>
/// <param name="Version">Raised only when the shape of this document changes.</param>
/// <param name="Envelope">The JSON Schema of the envelope every event comes in.</param>
/// <param name="Events">Every event the instance can send, sorted by type.</param>
public sealed record EventCatalogDocument(int Version, JsonElement Envelope, IReadOnlyList<EventCatalogEntry> Events);

/// <summary>One event type in the catalog.</summary>
/// <param name="Type">The event type, such as <c>project.created</c>.</param>
/// <param name="Summary">One short line.</param>
/// <param name="Description">When the event is sent.</param>
/// <param name="Resource">
/// The noun the event's <c>resource</c> names, such as <c>table</c>, or <c>null</c> when the event is about no resource
/// (spec 0008).
/// </param>
/// <param name="Payload">The JSON Schema of its payload.</param>
public sealed record EventCatalogEntry(string Type, string Summary, string Description, string? Resource, JsonElement Payload);
