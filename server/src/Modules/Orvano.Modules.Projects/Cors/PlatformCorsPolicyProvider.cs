using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Cors;

/// <summary>
/// The CORS policy of <c>client</c> endpoints (spec 0012, "CORS"). Any other policy name, including the <c>null</c>
/// a management route or routing's <c>405</c> endpoint carries, gets no CORS at all. A preflight carries no project, so
/// it is allowed for an origin registered on any project; a real request only for an origin of the project its
/// <c>Orvano-Project</c> header names. Never <c>*</c>, never credentials.
/// </summary>
internal sealed class PlatformCorsPolicyProvider(WebOriginSnapshot origins) : ICorsPolicyProvider
{
    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (policyName != ApiCors.PolicyName)
        {
            return Task.FromResult<CorsPolicy?>(null);
        }

        Func<string, bool> allowed;
        if (IsPreflight(context.Request))
        {
            allowed = origins.IsKnown;
        }
        else if (context.Request.Headers[ApiHeaders.Project] is { Count: > 0 } values
            && OrvanoId.TryParse<ProjectId>(values[0], out var projectId, out _))
        {
            allowed = origin => origins.IsAllowed(projectId, origin);
        }
        else
        {
            allowed = static _ => false;
        }

        var policy = new CorsPolicyBuilder()
            .SetIsOriginAllowed(allowed)
            .WithMethods([.. ApiCors.AllowedMethods])
            .WithHeaders([.. ApiHeaders.AllowedRequestHeaders])
            .WithExposedHeaders([.. ApiHeaders.ExposedResponseHeaders])
            .SetPreflightMaxAge(ApiCors.PreflightMaxAge)
            .DisallowCredentials()
            .Build();
        return Task.FromResult<CorsPolicy?>(policy);
    }

    public static bool IsPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method) && request.Headers.ContainsKey("Access-Control-Request-Method");
}
