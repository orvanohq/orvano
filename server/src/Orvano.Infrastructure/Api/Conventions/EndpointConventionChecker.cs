using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Wire.Paging;

namespace Orvano.Infrastructure.Api.Conventions;

/// <summary>
/// Checks a host's endpoint list against spec 0006 ("Endpoint conventions", AC-8) and the endpoint rules of spec 0007
/// (an operation ID, a summary, paging that matches, nothing hidden). A function over a list, so a test can run it on
/// the real host and on a host built with deliberately bad endpoints. <c>allowHidden</c> is true only for the test host.
/// </summary>
internal static partial class EndpointConventionChecker
{
    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "POST", "PATCH", "DELETE" };

    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources, bool allowHidden) =>
        Check(sources.SelectMany(source => source.Endpoints), allowHidden);

    public static IReadOnlyList<string> Check(IEnumerable<Endpoint> endpoints, bool allowHidden)
    {
        var violations = new List<string>();
        var operationIds = new Dictionary<string, int>(StringComparer.Ordinal);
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

            // Spec 0045: a tus operation may also use HEAD, which tus clients send to learn an upload's offset.
            var tus = endpoint.Metadata.GetMetadata<TusMetadata>() is not null;
            foreach (var verb in methods.Where(m => !AllowedMethods.Contains(m) && !(tus && HttpMethods.IsHead(m))))
            {
                violations.Add($"{name}: uses {verb}; only GET, POST, PATCH and DELETE are allowed (and HEAD on a tus endpoint).");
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

            CheckContract(violations, name, endpoint, method, allowHidden, operationIds);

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

    // Spec 0007, "Endpoint rules and the lint". A hidden endpoint skips the first five rules.
    private static void CheckContract(List<string> violations, string name, RouteEndpoint endpoint, MethodInfo? method, bool allowHidden, Dictionary<string, int> operationIds)
    {
        if (endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>() is { ExcludeFromDescription: true })
        {
            if (!allowHidden)
            {
                violations.Add($"{name}: is hidden from the contract (ExcludeFromDescription).");
            }

            return;
        }

        var operationId = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        if (string.IsNullOrEmpty(operationId))
        {
            violations.Add($"{name}: needs an operation ID (WithName).");
        }
        else if (!OperationId().IsMatch(operationId))
        {
            violations.Add($"{name}: the operation ID '{operationId}' is not <group>.<method> in snake_case.");
        }
        else if (operationIds.TryGetValue(operationId, out var count))
        {
            operationIds[operationId] = count + 1;
            if (count == 1)
            {
                violations.Add($"{name}: the operation ID '{operationId}' is used twice.");
            }
        }
        else
        {
            operationIds[operationId] = 1;
        }

        if (string.IsNullOrWhiteSpace(endpoint.Metadata.GetMetadata<IEndpointSummaryMetadata>()?.Summary))
        {
            violations.Add($"{name}: needs a summary (WithSummary).");
        }

        var takesPage = method?.GetParameters().Any(p => p.ParameterType == typeof(PageRequest)) == true;
        var answersPage = SuccessTypes(endpoint, method).Any(IsPage);
        if (takesPage && !answersPage)
        {
            violations.Add($"{name}: takes PageRequest but does not answer Page<T>.");
        }
        else if (answersPage && !takesPage)
        {
            violations.Add($"{name}: answers Page<T> but does not take PageRequest.");
        }
    }

    // The success body types: produced 2xx types, and the handler's return type unwrapped through Task and typed results.
    private static IEnumerable<Type> SuccessTypes(RouteEndpoint endpoint, MethodInfo? method)
    {
        foreach (var produced in endpoint.Metadata.OfType<IProducesResponseTypeMetadata>())
        {
            if (produced.StatusCode is >= 200 and < 300 && produced.Type is { } type)
            {
                yield return type;
            }
        }

        if (method is not null)
        {
            foreach (var type in Unwrap(method.ReturnType, 0))
            {
                yield return type;
            }
        }
    }

    private static IEnumerable<Type> Unwrap(Type type, int depth)
    {
        if (depth > 8)
        {
            yield break;
        }

        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(Task<>) || type.GetGenericTypeDefinition() == typeof(ValueTask<>)
            || typeof(IResult).IsAssignableFrom(type)))
        {
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var inner in Unwrap(argument, depth + 1))
                {
                    yield return inner;
                }
            }

            yield break;
        }

        yield return type;
    }

    private static bool IsPage(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Page<>);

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

    [GeneratedRegex("^[a-z][a-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeCase();

    [GeneratedRegex("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OperationId();
}
