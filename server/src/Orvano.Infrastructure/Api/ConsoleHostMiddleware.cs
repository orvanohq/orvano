using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api;

/// <summary>
/// Right after routing (spec 0105, AC-4 and AC-7): with a console address set, a route that does not belong on the
/// request's host answers <c>404</c> <c>route.not_found</c>, naming the address that serves it, before CORS, any
/// credential, any limit and any handler. The console host refuses by default: a new route is closed there until
/// somebody marks it.
/// </summary>
internal sealed class ConsoleHostMiddleware(RequestDelegate next, ConsoleHost hosts, PublicUrl publicUrl)
{
    public Task InvokeAsync(HttpContext context)
    {
        // No match keeps its 404, and routing's own 405 and 415 endpoints are no RouteEndpoint.
        if (!hosts.IsSplit || context.GetEndpoint() is not RouteEndpoint endpoint)
        {
            return next(context);
        }

        var kind = hosts.Of(context);
        if (Allows(kind, endpoint))
        {
            return next(context);
        }

        // As if nothing matched, so no metric, log scope or usage count names a route this host does not serve.
        context.SetEndpoint(null);
        context.Request.RouteValues.Clear();
        var writer = ProblemWriter.For(context);
        return kind == HostKind.Console
            ? writer.WriteAsync(context, PlatformErrors.RouteNotFound,
                $"This address serves the Orvano console only. The API is at {publicUrl.Origin}.", $"Send this request to {publicUrl.Origin}.")
            : writer.WriteAsync(context, PlatformErrors.RouteNotFound,
                $"The console has its own address on this server, and people sign in there: {publicUrl.ConsoleOrigin}.",
                $"Open {publicUrl.Console("/console/")} to sign in, or use orvano login or an API key with {publicUrl.Origin}.");
    }

    /// <summary>Whether <paramref name="endpoint"/> answers on a host of this kind.</summary>
    internal static bool Allows(HostKind kind, Endpoint endpoint)
    {
        var placement = endpoint.Metadata.GetMetadata<HostPlacementMetadata>()?.Placement;
        return kind switch
        {
            HostKind.Console => placement is HostPlacement.Both or HostPlacement.Console
                || (placement is null && endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface == ApiSurface.Management),
            HostKind.Api => placement is not HostPlacement.Console,
            _ => true,
        };
    }
}
