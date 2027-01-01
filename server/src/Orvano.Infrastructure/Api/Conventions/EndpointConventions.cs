using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Conventions;

/// <summary>The CORS policy of <c>client</c> endpoints (spec 0012). The Projects module answers it from the registered web platforms.</summary>
public static class ApiCors
{
    /// <summary>The policy name every <c>client</c> endpoint carries.</summary>
    public const string PolicyName = "orvano-client";

    /// <summary>How long a browser may keep a preflight answer: 600 seconds.</summary>
    public static readonly TimeSpan PreflightMaxAge = TimeSpan.FromSeconds(600);

    /// <summary>The methods a browser may send across origins.</summary>
    public static IReadOnlyList<string> AllowedMethods { get; } = ["GET", "POST", "PATCH", "DELETE"];

    /// <summary>Whether the endpoint carries the CORS mark of a <c>client</c> endpoint.</summary>
    public static bool IsMarked(Endpoint? endpoint) =>
        endpoint?.Metadata.GetMetadata<Microsoft.AspNetCore.Cors.Infrastructure.IEnableCorsAttribute>()?.PolicyName == PolicyName;
}

/// <summary>The surface tag on an endpoint.</summary>
public sealed record SurfaceMetadata(ApiSurface Surface);

/// <summary>
/// Marks an endpoint outside the <c>client</c> and <c>server</c> surfaces whose requests count as a project's app traffic
/// (spec 0084, AC-1: the <c>/fn</c> function call route).
/// </summary>
public sealed class UsageCountedMetadata
{
    internal static readonly UsageCountedMetadata Instance = new();

    private UsageCountedMetadata()
    {
    }
}

/// <summary>Marks an endpoint whose response holds a secret shown only once: its body is never saved for a replay.</summary>
public sealed class SecretResponseMetadata
{
    internal static readonly SecretResponseMetadata Instance = new();

    private SecretResponseMetadata()
    {
    }
}

/// <summary>
/// Marks a <c>POST</c>, <c>PATCH</c> or <c>DELETE</c> whose <c>Idempotency-Key</c> is accepted and ignored (spec 0016:
/// today only the session refresh, whose grace is its retry safety). A named exception to spec 0006.
/// </summary>
public sealed class IgnoresIdempotencyKeyMetadata
{
    internal static readonly IgnoresIdempotencyKeyMetadata Instance = new();

    private IgnoresIdempotencyKeyMetadata()
    {
    }
}

/// <summary>
/// Marks a <c>201</c> that creates many resources and so sends no <c>Location</c> (spec 0032: the bulk row insert).
/// </summary>
public sealed class WithoutLocationMetadata
{
    internal static readonly WithoutLocationMetadata Instance = new();

    private WithoutLocationMetadata()
    {
    }
}

/// <summary>
/// Marks an endpoint that reads its own body as a stream (spec 0041: uploads), with the most bytes it may take. Stage 9
/// leaves its body alone (it is an <see cref="Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata"/>), the
/// idempotency request hash covers its <c>Content-Length</c> instead of its bytes, and while it runs the idempotency
/// stage keeps the key's claim alive, so a retry during a long upload waits instead of running beside it.
/// </summary>
public sealed class StreamedBodyMetadata(long maxRequestBodySize) : Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata
{
    /// <inheritdoc />
    public long? MaxRequestBodySize { get; } = maxRequestBodySize;
}

/// <summary>
/// Gives a JSON endpoint its own body cap in place of <c>Api:MaxJsonBodyBytes</c> (spec 0060: the inline deploy). Stage 9
/// still reads the whole body into memory, so the idempotency hash covers its bytes, and refuses a larger body with
/// <paramref name="tooLarge"/> before any parsing.
/// </summary>
public sealed class JsonBodyLimitMetadata(long maxBytes, ErrorDefinition tooLarge)
{
    /// <summary>The most bytes the body may hold as sent.</summary>
    public long MaxBytes { get; } = maxBytes;

    /// <summary>The error a larger body answers.</summary>
    public ErrorDefinition TooLarge { get; } = tooLarge;
}

/// <summary>
/// Marks a <c>GET</c> that upgrades to a WebSocket and answers <c>101</c> (spec 0042: <c>realtime.connect</c>). The
/// contract keeps it as <c>x-orvano-websocket: true</c>, and the SDK generator makes no method for it.
/// </summary>
public sealed class WebSocketMetadata
{
    internal static readonly WebSocketMetadata Instance = new();

    private WebSocketMetadata()
    {
    }
}

/// <summary>
/// Marks a <c>GET</c> whose address a browser opens itself, such as a file link in an <c>&lt;img&gt;</c> tag (spec 0043:
/// <c>file.serve</c>). The contract keeps it as <c>x-orvano-url: true</c>, and the SDK generator makes no method for it;
/// the SDKs build the address instead.
/// </summary>
public sealed class ServedByUrlMetadata
{
    internal static readonly ServedByUrlMetadata Instance = new();

    private ServedByUrlMetadata()
    {
    }
}

/// <summary>
/// Marks a tus 1.0.0 operation (spec 0045: the resumable upload create, head, append and cancel). The contract keeps it
/// as <c>x-orvano-tus: true</c>, the SDK generator makes no method for it (the SDKs hold their own tus client), and it
/// alone may use <c>HEAD</c>.
/// </summary>
public sealed class TusMetadata
{
    internal static readonly TusMetadata Instance = new();

    private TusMetadata()
    {
    }
}

/// <summary>The error codes an endpoint can answer, besides the platform codes. The contract lists them (spec 0007).</summary>
public sealed record DeclaredErrorsMetadata(IReadOnlyList<ErrorDefinition> Errors);

/// <summary>The endpoint conventions of spec 0006 ("Endpoint conventions").</summary>
public static class EndpointConventions
{
    /// <summary>
    /// Tags the endpoint <c>client</c>, <c>server</c> or <c>management</c>. Exactly one per <c>/v1</c> endpoint. A
    /// <c>client</c> endpoint also gets the CORS mark (<see cref="ApiCors.PolicyName"/>, spec 0012), which makes routing
    /// match a browser's preflight to it; the other two never answer a preflight.
    /// </summary>
    public static TBuilder WithSurface<TBuilder>(this TBuilder builder, ApiSurface surface)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return surface == ApiSurface.Client
            ? builder.WithMetadata(new SurfaceMetadata(surface), new EnableCorsAttribute(ApiCors.PolicyName))
            : builder.WithMetadata(new SurfaceMetadata(surface));
    }

    /// <summary>Marks a response that holds a secret shown only once, such as a new key. Its body is never stored.</summary>
    public static TBuilder WithSecretResponse<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(SecretResponseMetadata.Instance);
    }

    /// <summary>
    /// The endpoint's requests count as the project's app traffic in its usage figures although it is on no API surface
    /// (spec 0084, AC-1). Only for an endpoint a spec names (spec 0084: <c>/fn</c>).
    /// </summary>
    public static TBuilder CountsAsAppRequest<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(UsageCountedMetadata.Instance);
    }

    /// <summary>
    /// The endpoint accepts <c>Idempotency-Key</c> and ignores it: nothing is claimed, saved or replayed. Only for an
    /// endpoint a spec names (spec 0016: the session refresh).
    /// </summary>
    public static TBuilder IgnoresIdempotencyKey<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(IgnoresIdempotencyKeyMetadata.Instance);
    }

    /// <summary>
    /// The endpoint streams its own body of at most <paramref name="maxRequestBodySize"/> bytes (spec 0041): no stage
    /// buffers it, and an <c>Idempotency-Key</c> claim is kept alive while it runs.
    /// </summary>
    public static TBuilder WithStreamedBody<TBuilder>(this TBuilder builder, long maxRequestBodySize)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequestBodySize);
        return builder.WithMetadata(new StreamedBodyMetadata(maxRequestBodySize));
    }

    /// <summary>
    /// The endpoint's JSON body may hold up to <paramref name="maxBytes"/> bytes instead of <c>Api:MaxJsonBodyBytes</c>;
    /// a larger one answers <paramref name="tooLarge"/> (spec 0060).
    /// </summary>
    public static TBuilder WithJsonBodyLimit<TBuilder>(this TBuilder builder, long maxBytes, ErrorDefinition tooLarge)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(tooLarge);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return builder.WithMetadata(new JsonBodyLimitMetadata(maxBytes, tooLarge));
    }

    /// <summary>
    /// Asks <paramref name="admit"/> before stage 9 reads the endpoint's JSON body (spec 0062, AC-9): it refuses the request,
    /// or names the budget the body is taken from and the time it may take.
    /// </summary>
    public static TBuilder AdmitsBody<TBuilder>(this TBuilder builder, Func<HttpContext, Task<BodyAdmission>> admit)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(admit);
        return builder.WithMetadata(new BodyAdmissionMetadata(admit));
    }

    /// <summary>The endpoint's <c>201</c> sends no <c>Location</c>, since it creates many resources (spec 0032).</summary>
    public static TBuilder WithoutLocation<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(WithoutLocationMetadata.Instance);
    }

    /// <summary>
    /// The endpoint upgrades to a WebSocket: its success is <c>101</c>, described with <c>Produces(101)</c> (spec 0042).
    /// Only for an endpoint a spec names.
    /// </summary>
    public static TBuilder WebSocket<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(WebSocketMetadata.Instance);
    }

    /// <summary>
    /// The endpoint is opened by its address alone, as a link (spec 0043): no SDK method wraps it. Only for an endpoint a
    /// spec names.
    /// </summary>
    public static TBuilder ServedByUrl<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(ServedByUrlMetadata.Instance);
    }

    /// <summary>
    /// The endpoint speaks tus 1.0.0 (spec 0045): its headers are its interface, it may use <c>HEAD</c>, and no SDK
    /// method is generated for it. Only for an endpoint a spec names.
    /// </summary>
    public static TBuilder Tus<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(TusMetadata.Instance);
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
