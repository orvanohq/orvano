using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.Conventions;

namespace Orvano.Modules.Projects.Cors;

/// <summary>
/// The first part of stage 5a (spec 0012), ahead of the framework's CORS middleware: for every request to a
/// <c>client</c> endpoint, a <c>Response.OnStarting</c> callback that runs after the CORS service's own, so it sees the
/// final headers on every answer, <c>401</c>, <c>404</c> and exception answers included. It adds <c>Vary: Origin</c>
/// when it is missing, and counts a request with an <c>Origin</c> that got no allow header.
/// </summary>
internal sealed class CorsStage(RequestDelegate next, ProjectsMetrics metrics)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (ApiCors.IsMarked(context.GetEndpoint()))
        {
            var preflight = PlatformCorsPolicyProvider.IsPreflight(context.Request);
            var sentOrigin = context.Request.Headers.ContainsKey(HeaderNames.Origin);
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                if (!headers.Vary.Any(v => v is not null && v.Split(',').Any(p => p.Trim().Equals(HeaderNames.Origin, StringComparison.OrdinalIgnoreCase))))
                {
                    headers.Append(HeaderNames.Vary, HeaderNames.Origin);
                }

                if (sentOrigin && !headers.ContainsKey(HeaderNames.AccessControlAllowOrigin))
                {
                    metrics.CorsRefused(preflight);
                }

                return Task.CompletedTask;
            });
        }

        return next(context);
    }
}
