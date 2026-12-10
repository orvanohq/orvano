using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Contract;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Realtime;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>The contract documents of one host, before they are written.</summary>
/// <param name="OpenApi">The OpenAPI document as a JSON tree, in its canonical form.</param>
/// <param name="Events">The event catalog.</param>
/// <param name="Errors">The error catalog.</param>
/// <param name="Realtime">The realtime protocol (spec 0042).</param>
internal sealed record ContractDocuments(JsonObject OpenApi, EventCatalogDocument Events, ErrorCatalogDocument Errors, JsonObject Realtime);

/// <summary>
/// Builds the contract of the composed host (spec 0007, "The contract builder"): reads the OpenAPI document through
/// <see cref="IOpenApiDocumentProvider"/>, writes it as OpenAPI 3.1 JSON, runs the post pass and the ordering rules on
/// the tree, then builds the two catalogs from <see cref="ErrorCatalog"/> and <see cref="EventCatalog"/>. Building never
/// throws for a badly declared endpoint; two types with one schema name do throw.
/// </summary>
internal sealed class ContractBuilder(IServiceProvider services)
{
    /// <summary>The version of both catalogs' shape.</summary>
    public const int CatalogVersion = 1;

    private const string ErrorsPage = "/docs/api/errors/#";

    public async Task<ContractDocuments> BuildAsync(CancellationToken cancellationToken)
    {
        var provider = services.GetRequiredKeyedService<IOpenApiDocumentProvider>(ContractDocument.Name);
        var document = await provider.GetOpenApiDocumentAsync(cancellationToken).ConfigureAwait(false);

        string json;
        using (var text = new StringWriter(CultureInfo.InvariantCulture))
        {
            document.SerializeAsV31(new OpenApiJsonWriter(text));
            json = text.ToString();
        }

        var tree = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidOperationException("The OpenAPI document is empty.");
        ContractPostPass.Apply(tree);
        return new ContractDocuments(tree, Events(), Errors(tree), Realtime());
    }

    private ErrorCatalogDocument Errors(JsonObject openApi)
    {
        var schemas = openApi["components"]?["schemas"] as JsonObject ?? [];
        var problem = Inline(schemas["Problem"] ?? throw new InvalidOperationException("The document has no Problem schema."), schemas, 0);
        var entries = services.GetRequiredService<ErrorCatalog>().All
            .Select(d => new ErrorCatalogEntry(d.Code, d.Status, d.Title, d.Description, d.DefaultHint, d.DocsPath ?? ErrorsPage + d.Code, d.Type))
            .ToList();
        return new ErrorCatalogDocument(CatalogVersion, ErrorDefinition.TypeBase, Element(problem), entries);
    }

    private EventCatalogDocument Events()
    {
        var options = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = WireSchemaRules.TransformCatalogNode,
        };

        var entries = services.GetRequiredService<EventCatalog>().All
            .Select(d => new EventCatalogEntry(d.Type, d.Summary, d.Description, d.Resource, Element(options.GetJsonSchemaAsNode(d.PayloadType, exporter))))
            .ToList();
        return new EventCatalogDocument(CatalogVersion, Element(options.GetJsonSchemaAsNode(typeof(EventEnvelope), exporter)), entries);
    }

    // contract/realtime.yaml (spec 0042): the socket protocol, from the Wire facts and records, so it cannot drift.
    private JsonObject Realtime()
    {
        var options = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = WireSchemaRules.TransformCatalogNode,
        };

        JsonObject Messages(IReadOnlyList<RealtimeMessageInfo> messages, bool fromClient)
        {
            var result = new JsonObject();
            foreach (var message in messages)
            {
                var schema = options.GetJsonSchemaAsNode(message.Shape, exporter);
                if (schema["properties"]?["type"] is JsonObject type)
                {
                    type["const"] = message.Type;
                }

                // The server reads a client message leniently: a nullable field may be left out, and unknown ones are ignored.
                if (fromClient && schema is JsonObject shape)
                {
                    Lenient(shape);
                }

                result[message.Type] = new JsonObject { ["description"] = message.Description, ["schema"] = schema };
            }

            return result;
        }

        // Also inside nested objects and arrays, such as a resume's entries (spec 0046).
        static void Lenient(JsonObject shape)
        {
            shape.Remove("additionalProperties");
            if (shape["required"] is JsonArray required && shape["properties"] is JsonObject properties)
            {
                foreach (var name in required.Select(n => n!.GetValue<string>()).ToList())
                {
                    // A field of any JSON (a presence state, a broadcast payload, spec 0044) exports as the schema true, which takes null.
                    var field = properties[name];
                    if (field is not JsonObject || (field["type"] is JsonArray kinds && kinds.Any(k => k?.GetValue<string>() == "null")))
                    {
                        required.Remove(required.First(n => n!.GetValue<string>() == name));
                    }
                }
            }

            if (shape["properties"] is JsonObject nested)
            {
                foreach (var (_, field) in nested)
                {
                    if (field is JsonObject child && (child["properties"] is not null || child["items"] is not null))
                    {
                        Lenient(child);
                    }
                }
            }

            if (shape["items"] is JsonObject items)
            {
                Lenient(items);
            }
        }

        var channels = new JsonArray();
        foreach (var channel in RealtimeProtocol.Channels)
        {
            channels.Add(new JsonObject
            {
                ["pattern"] = channel.Pattern,
                ["grammar"] = channel.Grammar,
                ["filter"] = channel.Filter,
                ["description"] = channel.Description,
            });
        }

        var filterTypes = new JsonObject();
        foreach (var filter in RealtimeProtocol.FilterTypes)
        {
            filterTypes[filter.Column] = new JsonObject { ["value"] = filter.Value, ["description"] = filter.Description };
        }

        var errors = new JsonArray();
        foreach (var error in RealtimeErrors.All.Where(e => e != RealtimeErrors.UpgradeRequired && e != RealtimeErrors.ProtocolUnsupported && e != RealtimeErrors.ConnectionLimit))
        {
            errors.Add(new JsonObject { ["code"] = error.Code, ["description"] = error.Description });
        }

        var closeCodes = new JsonObject();
        foreach (var close in RealtimeProtocol.CloseCodes)
        {
            closeCodes[close.Code.ToString(CultureInfo.InvariantCulture)] = new JsonObject { ["meaning"] = close.Meaning, ["client_should"] = close.ClientShould };
        }

        return new JsonObject
        {
            ["version"] = CatalogVersion,
            ["protocol"] = RealtimeProtocol.Subprotocol,
            ["endpoint"] = RealtimeProtocol.ConnectOperation,
            ["window_seconds"] = RealtimeProtocol.WindowSeconds,
            ["client_messages"] = Messages(RealtimeProtocol.ClientMessages, fromClient: true),
            ["server_messages"] = Messages(RealtimeProtocol.ServerMessages, fromClient: false),
            ["reserved_messages"] = new JsonArray([.. RealtimeProtocol.ReservedMessages.Select(m => (JsonNode)m)]),
            ["channels"] = channels,
            ["filter_types"] = filterTypes,
            ["errors"] = errors,
            ["credential_errors"] = "A refused auth answers the code the REST API gives that credential (auth.*, api_key.*, agent_token.*, project.mismatch), then closes 4001.",
            ["close_codes"] = closeCodes,
        };
    }

    // A copy of the schema with every reference to a component replaced by the component itself.
    private static JsonNode Inline(JsonNode node, JsonObject schemas, int depth)
    {
        if (depth > 32)
        {
            throw new InvalidOperationException("The Problem schema nests too deep to inline.");
        }

        switch (node)
        {
            case JsonObject o when o["$ref"] is JsonValue reference && reference.GetValue<string>() is { } target
                && target.StartsWith("#/components/schemas/", StringComparison.Ordinal):
                var name = target["#/components/schemas/".Length..];
                return Inline(schemas[name] ?? throw new InvalidOperationException($"The schema '{name}' does not exist."), schemas, depth + 1);
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, value) in o)
                {
                    copy[key] = value is null ? null : Inline(value, schemas, depth + 1);
                }

                return copy;
            case JsonArray a:
                return new JsonArray([.. a.Select(item => item is null ? null : Inline(item, schemas, depth + 1))]);
            default:
                return node.DeepClone();
        }
    }

    private static JsonElement Element(JsonNode node)
    {
        using var parsed = JsonDocument.Parse(node.ToJsonString());
        return parsed.RootElement.Clone();
    }
}
