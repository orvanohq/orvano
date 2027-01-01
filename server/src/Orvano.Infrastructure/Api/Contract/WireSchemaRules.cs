using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Microsoft.OpenApi;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The wire rules of spec 0006 as schema rules (spec 0007, "Schemas"), shared by the OpenAPI schema transformer and the
/// catalogs' payload schemas: an ID is a string with the pattern of its prefix, a timestamp is a <c>date-time</c>
/// string, and every field of an event payload is required.
/// </summary>
internal static partial class WireSchemaRules
{
    /// <summary>The pattern of an ID with this prefix: the prefix, an underscore and 26 lowercase Crockford base32 characters.</summary>
    public static string IdPattern(string prefix) => $"^{prefix}_[0-9a-hjkmnp-tv-z]{{{OrvanoId.SuffixLength}}}$";

    /// <summary>The pattern of <c>actor.id</c> in an event envelope: an account, user, API key, agent or function ID.</summary>
    public const string ActorIdPattern = "^(acc|usr|key|agt|fnc)_[0-9a-hjkmnp-tv-z]{26}$";

    /// <summary>Copies the keywords this generator emits from one schema into another.</summary>
    public static void CopyInto(OpenApiSchema source, OpenApiSchema target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        target.Type = source.Type;
        target.Format = source.Format;
        target.Pattern = source.Pattern;
        target.Enum = source.Enum;
        target.Items = source.Items;
        target.Properties = source.Properties;
        target.Required = source.Required;
        target.AdditionalProperties = source.AdditionalProperties;
        target.AdditionalPropertiesAllowed = source.AdditionalPropertiesAllowed;
        target.OneOf = source.OneOf;
        target.AnyOf = source.AnyOf;
        target.AllOf = source.AllOf;
        target.MinLength = source.MinLength;
        target.MaxLength = source.MaxLength;
        target.Minimum = source.Minimum;
        target.Maximum = source.Maximum;
        target.Default = source.Default;
        target.Metadata = source.Metadata;
    }

    /// <summary>
    /// The <c>TransformSchemaNode</c> of the catalogs' <see cref="JsonSchemaExporter"/> calls: ID patterns, timestamps,
    /// and every property of an object required.
    /// </summary>
    public static JsonNode TransformCatalogNode(JsonSchemaExporterContext context, JsonNode schema)
    {
        var type = context.TypeInfo.Type;
        if (type == typeof(System.Text.Json.JsonElement))
        {
            return new JsonObject();
        }

        // An ID and a timestamp have custom converters, so the exporter knows nothing of them (it gives "true").
        var nullable = Nullable.GetUnderlyingType(type) is not null || (schema is JsonObject maybe && IsNullable(maybe));
        if (OrvanoId.FindByType(type) is { } kind)
        {
            return new JsonObject
            {
                ["type"] = nullable ? new JsonArray("string", "null") : "string",
                ["pattern"] = IdPattern(kind.Prefix),
            };
        }

        if ((Nullable.GetUnderlyingType(type) ?? type) == typeof(DateTimeOffset))
        {
            return new JsonObject
            {
                ["type"] = nullable ? new JsonArray("string", "null") : "string",
                ["format"] = "date-time",
            };
        }

        if (schema is not JsonObject node)
        {
            return schema;
        }

        // Spec 0008: an actor's ID is the prefixed ID that fits its type, or null for the system.
        if (type == typeof(EventActor) && node["properties"] is JsonObject actor)
        {
            actor["id"] = new JsonObject
            {
                ["type"] = new JsonArray("string", "null"),
                ["pattern"] = ActorIdPattern,
            };
        }

        if (node["properties"] is JsonObject properties)
        {
            var omitted = context.TypeInfo.Properties.Where(IsOmittedWhenNull).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            node["required"] = new JsonArray([.. properties.Select(p => p.Key).Where(k => !omitted.Contains(k)).Select(k => JsonValue.Create(k))]);
        }

        return node;
    }

    private static bool IsNullable(JsonObject node) =>
        node["type"] is JsonArray types && types.Any(t => t?.GetValue<string>() == "null");
}
