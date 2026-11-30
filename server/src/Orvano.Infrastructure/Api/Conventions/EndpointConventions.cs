using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Conventions;

/// <summary>The surface tag on an endpoint.</summary>
public sealed record SurfaceMetadata(ApiSurface Surface);

/// <summary>Marks an endpoint whose response holds a secret shown only once: its body is never saved for a replay.</summary>
public sealed class SecretResponseMetadata
{
    internal static readonly SecretResponseMetadata Instance = new();

    private SecretResponseMetadata()
    {
    }
}

/// <summary>The error codes an endpoint can answer, besides the platform codes. The contract lists them (spec 0007).</summary>
public sealed record DeclaredErrorsMetadata(IReadOnlyList<ErrorDefinition> Errors);

/// <summary>The endpoint conventions of spec 0006 ("Endpoint conventions").</summary>
public static class EndpointConventions
{
    /// <summary>Tags the endpoint <c>client</c>, <c>server</c> or <c>management</c>. Exactly one per <c>/v1</c> endpoint.</summary>
    public static TBuilder WithSurface<TBuilder>(this TBuilder builder, ApiSurface surface)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new SurfaceMetadata(surface));
    }

    /// <summary>Marks a response that holds a secret shown only once, such as a new key. Its body is never stored.</summary>
    public static TBuilder WithSecretResponse<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(SecretResponseMetadata.Instance);
    }

    /// <summary>Lists the error codes the endpoint can answer. The platform codes are implied.</summary>
    public static TBuilder WithErrors<TBuilder>(this TBuilder builder, params ErrorDefinition[] errors)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new DeclaredErrorsMetadata(errors));
    }
}

/// <summary>
/// The success results of spec 0006: <c>201</c> with <c>Location</c>, and <c>204</c>. They return typed results, so the
/// status and body type reach the contract (spec 0007).
/// </summary>
public static class ApiResults
{
    /// <summary><c>201</c> with the new resource as the body and its address in <c>Location</c>, a path under <c>/v1/</c>.</summary>
    public static Created<T> Created<T>(string location, T resource)
    {
        ArgumentException.ThrowIfNullOrEmpty(location);
        if (!location.StartsWith("/v1/", StringComparison.Ordinal))
        {
            throw new ArgumentException("A Location is a path that starts with /v1/.", nameof(location));
        }

        return TypedResults.Created(location, resource);
    }

    /// <summary><c>204</c> with no body.</summary>
    public static NoContent NoContent() => TypedResults.NoContent();
}
