using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>The one scope an API key must hold to call the endpoint (spec 0013, AC-13).</summary>
/// <param name="Scope">A name from <see cref="ApiScopes.All"/>.</param>
public sealed record RequiresScopeMetadata(string Scope);

/// <summary>Marks a <c>client</c> or <c>server</c> endpoint any live key may call, whatever its scopes.</summary>
public sealed class NoScopeMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly NoScopeMetadata Instance = new();

    private NoScopeMetadata()
    {
    }
}

/// <summary>
/// "This caller is limited to these scopes", set on <c>HttpContext.Features</c> by the stage in <c>Identify</c> that
/// signed in an API key (later an agent token). A caller without it (a person, a user token) is not judged by scopes.
/// </summary>
/// <param name="Scopes">The scopes the caller holds, compared exactly.</param>
public sealed record CallerScopes(IReadOnlySet<string> Scopes);

/// <summary>The scope marks of spec 0013. Every <c>client</c> and <c>server</c> endpoint that needs a caller carries exactly one.</summary>
public static class ScopeConventions
{
    /// <summary>
    /// Only a key that holds <paramref name="scope"/> may call the endpoint. Declares <c>auth.scope_required</c> and the
    /// key and token refusals. Throws when the scope is not one of <see cref="ApiScopes.All"/>, so a typo stops the host at startup.
    /// </summary>
    public static TBuilder RequiresScope<TBuilder>(this TBuilder builder, string scope)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!ApiScopes.IsKnown(scope))
        {
            throw new ArgumentException($"'{scope}' is not a scope. Use one of ApiScopes.All.", nameof(scope));
        }

        return builder.WithMetadata(new RequiresScopeMetadata(scope),
            new DeclaredErrorsMetadata([AccessErrors.ScopeRequired, .. CredentialErrors.Refusals]));
    }

    /// <summary>Any live key (or a user token, on a <c>client</c> endpoint) may call the endpoint. Declares the key and token refusals.</summary>
    public static TBuilder RequiresNoScope<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(NoScopeMetadata.Instance, new DeclaredErrorsMetadata([.. CredentialErrors.Refusals]));
    }

    /// <summary>The scope marks on an endpoint: <c>scope:&lt;name&gt;</c> once per distinct scope, and <c>none</c>.</summary>
    public static IReadOnlyList<string> MarksOf(IReadOnlyList<object> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var marks = new List<string>();
        marks.AddRange(metadata.OfType<RequiresScopeMetadata>().Select(m => "scope:" + m.Scope).Distinct(StringComparer.Ordinal));
        if (metadata.OfType<NoScopeMetadata>().Any())
        {
            marks.Add("none");
        }

        return marks;
    }

    /// <summary>The value of <c>x-orvano-scope</c>: the scope name, <c>none</c>, or <see langword="null"/> without a mark.</summary>
    public static string? ContractValueOf(IReadOnlyList<object> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.OfType<RequiresScopeMetadata>().LastOrDefault() is { } scope)
        {
            return scope.Scope;
        }

        return metadata.OfType<NoScopeMetadata>().Any() ? "none" : null;
    }

    /// <summary>The scopes the caller is limited to on this request, or <see langword="null"/> when it is not judged by scopes.</summary>
    public static IReadOnlySet<string>? CallerScopesOf(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<CallerScopes>()?.Scopes;
    }
}

/// <summary>
/// The scope mark rule of spec 0013 (AC-13), checked over built endpoints. <c>ScopeCoverageTests</c> runs it on the
/// real host and fails the build on any line.
/// </summary>
public static class ScopeCoverage
{
    /// <summary>One line per endpoint that breaks the rule; empty when every endpoint follows it.</summary>
    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var violations = new List<string>();
        foreach (var endpoint in sources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var route = "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/');
            var surface = endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface;
            if (!ApiPaths.IsV1(route) || surface is not (ApiSurface.Client or ApiSurface.Server))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var name = $"{string.Join(",", methods)} {route}";
            var marks = ScopeConventions.MarksOf(endpoint.Metadata);
            var anonymous = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null;
            if (anonymous)
            {
                if (marks.Count > 0)
                {
                    violations.Add($"{name} is anonymous and carries a scope mark ({string.Join(", ", marks)}). An anonymous endpoint never reads a key; remove the mark.");
                }

                continue;
            }

            if (marks.Count == 0)
            {
                violations.Add($"{name} carries no scope mark. Add .RequiresScope(ApiScopes.<Scope>) or .RequiresNoScope().");
            }
            else if (marks.Count > 1)
            {
                violations.Add($"{name} carries {marks.Count} scope marks ({string.Join(", ", marks)}). Keep exactly one.");
            }
            else if (marks[0].StartsWith("scope:", StringComparison.Ordinal) && ApiScopes.IsRead(marks[0]["scope:".Length..]) && methods.Any(ApiPaths.IsMutating))
            {
                violations.Add($"{name} makes a change and carries the read scope {marks[0]["scope:".Length..]}. A change needs a write scope.");
            }
        }

        return violations;
    }
}

/// <summary>
/// Marks a request property that holds scope names: the contract gives its items the scope list as their enum
/// (spec 0013, AC-20). The server still checks every value itself.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ScopeListAttribute : Attribute;
