using System.Text.Json.Nodes;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The served OpenAPI document as a JSON tree (spec 0035): what the MCP server derives its tools from. The same bytes
/// <c>/v1/contract/openapi.json</c> answers, built once on first use.
/// </summary>
public interface IContractDocument
{
    /// <summary>A fresh copy of the OpenAPI document; the caller may change it.</summary>
    Task<JsonObject> GetOpenApiAsync();
}

/// <summary>Reads <see cref="IContractDocument"/> from <see cref="ContractCache"/>.</summary>
internal sealed class ContractDocumentReader(ContractCache cache) : IContractDocument
{
    public async Task<JsonObject> GetOpenApiAsync()
    {
        var answer = await cache.GetAsync(ContractPart.OpenApi).ConfigureAwait(false);
        return JsonNode.Parse(answer.Body) as JsonObject
            ?? throw new InvalidOperationException("The OpenAPI document is not a JSON object.");
    }
}
