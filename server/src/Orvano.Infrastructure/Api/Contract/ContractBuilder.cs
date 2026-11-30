using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>The three contract documents of one host, before they are written.</summary>
/// <param name="OpenApi">The OpenAPI document as a JSON tree, in its canonical form.</param>
internal sealed record ContractDocuments(JsonObject OpenApi);

/// <summary>
/// Builds the contract of the composed host (spec 0007, "The contract builder"): reads the OpenAPI document through
/// <see cref="IOpenApiDocumentProvider"/>, writes it as OpenAPI 3.1 JSON, and runs the post pass and the ordering rules
/// on the tree. Building never throws for a badly declared endpoint; two types with one schema name do throw.
/// </summary>
internal sealed class ContractBuilder(IServiceProvider services)
{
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
        return new ContractDocuments(tree);
    }
}
