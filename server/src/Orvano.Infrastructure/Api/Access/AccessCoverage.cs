using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// The access mark rule of spec 0011 (AC-1), checked over built endpoints: every <c>/v1</c> <c>management</c> endpoint
/// carries exactly one access mark, and none lets a viewer make a change. <c>RoleCoverageTests</c> runs it on the real host.
/// </summary>
public static class AccessCoverage
{
    /// <summary>One line per endpoint that breaks the rule; empty when every endpoint follows it.</summary>
    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var violations = new List<string>();
        foreach (var endpoint in sources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var route = "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/');
            if (!ApiPaths.IsV1(route) || endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface != ApiSurface.Management)
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var name = $"{string.Join(",", methods)} {route}";
            var marks = AccessConventions.MarksOf(endpoint.Metadata);
            if (marks.Count == 0)
            {
                violations.Add($"{name} carries no access mark. Add .AllowAnonymous(), .RequiresSession() or .RequiresRole(...).");
            }
            else if (marks.Count > 1)
            {
                violations.Add($"{name} carries {marks.Count} access marks ({string.Join(", ", marks)}). Keep exactly one.");
            }
            else if (marks[0] == "role:" + ApiRoles.Viewer && methods.Any(ApiPaths.IsMutating))
            {
                violations.Add($"{name} lets a viewer make a change. A change needs .RequiresRole(ApiRole.Developer) or higher.");
            }
        }

        return violations;
    }
}
