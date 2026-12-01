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

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>The three contract documents of one host, before they are written.</summary>
/// <param name="OpenApi">The OpenAPI document as a JSON tree, in its canonical form.</param>
/// <param name="Events">The event catalog.</param>
/// <param name="Errors">The error catalog.</param>
internal sealed record ContractDocuments(JsonObject OpenApi, EventCatalogDocument Events, ErrorCatalogDocument Errors);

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
        return new ContractDocuments(tree, Events(), Errors(tree));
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
