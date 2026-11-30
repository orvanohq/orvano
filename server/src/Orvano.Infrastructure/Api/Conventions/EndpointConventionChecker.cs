using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Orvano.Infrastructure.Api.Conventions;

/// <summary>
/// Checks a host's endpoint list against spec 0006 ("Endpoint conventions", AC-8). A function over a list, so a test
/// can run it on the real host and on a host built with deliberately bad endpoints.
/// </summary>
internal static partial class EndpointConventionChecker
{
    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "POST", "PATCH", "DELETE" };

    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources) =>
        Check(sources.SelectMany(source => source.Endpoints));

    public static IReadOnlyList<string> Check(IEnumerable<Endpoint> endpoints)
    {
        var violations = new List<string>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern;
            var raw = "/" + (pattern.RawText ?? "").TrimStart('/');
            if (!raw.Equals("/v1", StringComparison.Ordinal) && !raw.StartsWith("/v1/", StringComparison.Ordinal))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var name = $"{string.Join(",", methods)} {raw}";

            var surfaces = endpoint.Metadata.GetOrderedMetadata<SurfaceMetadata>();
            if (surfaces.Count != 1)
            {
                violations.Add($"{name}: needs exactly one surface tag (WithSurface), has {surfaces.Count}.");
            }

            if (methods.Count == 0)
            {
                violations.Add($"{name}: must name its method.");
            }

            foreach (var verb in methods.Where(m => !AllowedMethods.Contains(m)))
            {
                violations.Add($"{name}: uses {verb}; only GET, POST, PATCH and DELETE are allowed.");
            }

            foreach (var segment in pattern.PathSegments)
            {
                foreach (var part in segment.Parts)
                {
                    switch (part)
                    {
                        case RoutePatternLiteralPart literal when !SnakeCase().IsMatch(literal.Content) && literal.Content != "v1":
                            violations.Add($"{name}: the path segment '{literal.Content}' is not snake_case.");
                            break;
                        case RoutePatternParameterPart parameter when !SnakeCase().IsMatch(parameter.Name):
                            violations.Add($"{name}: the route parameter '{parameter.Name}' is not snake_case.");
                            break;
                    }
                }
            }

            var accepts = endpoint.Metadata.GetMetadata<IAcceptsMetadata>();
            if (accepts?.RequestType is not null && methods.Any(m => HttpMethods.IsGet(m) || HttpMethods.IsDelete(m)))
            {
                violations.Add($"{name}: GET and DELETE take no JSON body.");
            }

            var method = endpoint.Metadata.GetMetadata<MethodInfo>();
            if (method is not null)
            {
                CheckParameters(violations, name, method);
            }

            var bodyTypes = new List<Type>();
            if (accepts?.RequestType is { } requestType)
            {
                bodyTypes.Add(requestType);
            }

            bodyTypes.AddRange(endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(p => p.Type).OfType<Type>());
            if (method is not null)
            {
                bodyTypes.Add(method.ReturnType);
            }

            foreach (var type in bodyTypes.Distinct())
            {
                if (FindDateTime(type, [], 0) is { } path)
                {
                    violations.Add($"{name}: {path} is a DateTime; use DateTimeOffset.");
                }
            }
        }

        return violations;
    }

    private static void CheckParameters(List<string> violations, string name, MethodInfo method)
    {
        foreach (var parameter in method.GetParameters())
        {
            foreach (var attribute in parameter.GetCustomAttributes(inherit: true))
            {
                var wire = attribute switch
                {
                    IFromRouteMetadata route => route.Name ?? parameter.Name,
                    IFromQueryMetadata query => query.Name ?? parameter.Name,
                    _ => null,
                };

                if (wire is not null && !SnakeCase().IsMatch(wire))
                {
                    violations.Add($"{name}: the parameter name '{wire}' is not snake_case.");
                }
            }
        }
    }

    // Walks a request or response type for a DateTime, through properties, collections, Task and generics.
    private static string? FindDateTime(Type type, HashSet<Type> seen, int depth)
    {
        if (depth > 16)
        {
            return null;
        }

        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(DateTime))
        {
            return type.Name;
        }

        if (type.IsPrimitive || type == typeof(string) || type.IsEnum || !seen.Add(type))
        {
            return null;
        }

        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                if (FindDateTime(argument, seen, depth + 1) is { } found)
                {
                    return found;
                }
            }
        }

        if (type.IsArray && type.GetElementType() is { } element)
        {
            return FindDateTime(element, seen, depth + 1);
        }

        if (typeof(IEnumerable).IsAssignableFrom(type)
            || type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true
            || type.Namespace?.StartsWith("Microsoft", StringComparison.Ordinal) == true)
        {
            return null;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (FindDateTime(property.PropertyType, seen, depth + 1) is { } found)
            {
                return $"{type.Name}.{property.Name}" + (found == nameof(DateTime) ? "" : $" ({found})");
            }
        }

        return null;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeCase();
}
