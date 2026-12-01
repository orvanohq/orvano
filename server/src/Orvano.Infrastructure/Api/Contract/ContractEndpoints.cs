using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using Orvano.Wire.Contract;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The three <c>/v1/contract</c> endpoints (spec 0007, "API surface"): public, behind the whole pipeline and the
/// anonymous rate limit, answered from <see cref="ContractCache"/> with an <c>ETag</c> and <c>Cache-Control: no-cache</c>.
/// </summary>
internal static class ContractEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        // Anonymous (spec 0010, AC-11): the contract answers with no credentials, and to a session caller too.
        var contract = v1.MapGroup("/contract").WithSurface(ApiSurface.Client).AllowAnonymous();

        contract.MapGet("/openapi", (HttpContext context, ContractCache cache) => cache.AnswerAsync(context, ContractPart.OpenApi))
            .WithName("contract.get_openapi")
            .WithSummary("Get the OpenAPI document of this instance.")
            .Produces<JsonElement>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status304NotModified);

        contract.MapGet("/events", (HttpContext context, ContractCache cache) => cache.AnswerAsync(context, ContractPart.Events))
            .WithName("contract.get_events")
            .WithSummary("Get the catalog of events this instance can send.")
            .Produces<EventCatalogDocument>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status304NotModified);

        contract.MapGet("/errors", (HttpContext context, ContractCache cache) => cache.AnswerAsync(context, ContractPart.Errors))
            .WithName("contract.get_errors")
            .WithSummary("Get the catalog of error codes this instance can answer with.")
            .Produces<ErrorCatalogDocument>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status304NotModified);
    }
}
