using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>
/// Stage 3's handler: maps every exception to a problem, in the order of spec 0006 ("OrvanoExceptionHandler"), and
/// always handles it. The response never carries exception text, a type name or a stack.
/// </summary>
public sealed partial class OrvanoExceptionHandler(ProblemWriter writer, IOptions<JsonOptions> jsonOptions, ILogger<OrvanoExceptionHandler> logger) : IExceptionHandler
{
    /// <summary>The SQLSTATE the dry run backstop raises.</summary>
    public const string DryRunCommitState = "OR002";

    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);

        var problem = Map(httpContext, exception);
        await writer.WriteAsync(httpContext, problem).ConfigureAwait(false);
        return true;
    }

    private ApiException Map(HttpContext httpContext, Exception exception)
    {
        switch (exception)
        {
            case ApiException api:
                return api;

            case BadHttpRequestException badRequest:
                if (FindIdProblem(httpContext) is { } idProblem)
                {
                    return idProblem;
                }

                if (FindInner<JsonException>(badRequest) is { } json)
                {
                    var body = httpContext.Features.Get<BufferedBodyFeature>()?.Body ?? ReadOnlyMemory<byte>.Empty;
                    return JsonBodyFailures.Explain(body, BodyType(httpContext), jsonOptions.Value.SerializerOptions, json);
                }

                return badRequest.StatusCode switch
                {
                    StatusCodes.Status408RequestTimeout => new ApiException(PlatformErrors.RequestTimeout, "The body arrived too slowly."),
                    StatusCodes.Status413PayloadTooLarge => new ApiException(PlatformErrors.RequestTooLarge, "The body is over the limit."),
                    StatusCodes.Status415UnsupportedMediaType => new ApiException(PlatformErrors.UnsupportedMediaType, "The body must be JSON."),
                    _ when BodyType(httpContext) is not null && IsMissingBody(httpContext) =>
                        new ApiException(PlatformErrors.RequestInvalid, "A JSON body is required."),
                    _ => new ApiException(PlatformErrors.RequestInvalid, "The request could not be read."),
                };

            case DatabaseNotReadyException:
                return ServiceUnavailable("The database is not ready yet.");

            case IdempotencyClaimLostException:
                return new ApiException(PlatformErrors.IdempotencyInProgress, "Another request with this key took over while this one was running.",
                    headers: RetryAfterOne);

            default:
                if (FindInner<PostgresException>(exception) is { SqlState: DryRunCommitState })
                {
                    LogDryRunCommit(logger, exception);
                }
                else
                {
                    LogUnhandled(logger, exception);
                }

                return new ApiException(PlatformErrors.InternalError, ProblemWriter.InternalDetail);
        }
    }

    internal static readonly IReadOnlyDictionary<string, string> RetryAfterOne = new Dictionary<string, string> { ["Retry-After"] = "1" };

    internal static ApiException ServiceUnavailable(string detail) =>
        new(PlatformErrors.ServiceUnavailable, detail, headers: new Dictionary<string, string> { ["Retry-After"] = "5" });

    private static bool IsMissingBody(HttpContext httpContext) =>
        httpContext.Request.ContentLength is null or 0 && httpContext.Features.Get<BufferedBodyFeature>() is not { Body.Length: > 0 };

    // The exception handler middleware clears the endpoint before handlers run; its feature keeps the original.
    private static Type? BodyType(HttpContext httpContext) =>
        (httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? httpContext.GetEndpoint())?.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType;

    private static T? FindInner<T>(Exception exception)
        where T : Exception
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is T found)
            {
                return found;
            }
        }

        return null;
    }

    private static ApiException? FindIdProblem(HttpContext httpContext)
    {
        var feature = httpContext.Features.Get<IExceptionHandlerFeature>();
        if (feature?.Endpoint is not { } endpoint)
        {
            return null;
        }

        foreach (var parameter in endpoint.Metadata.GetOrderedMetadata<IParameterBindingMetadata>())
        {
            if (OrvanoId.FindByType(parameter.ParameterInfo.ParameterType) is not { } kind)
            {
                continue;
            }

            var (wireName, raw) = ReadRaw(httpContext, feature, parameter.ParameterInfo);
            if (raw is null || OrvanoId.TryParse(raw, kind, out _, out var error))
            {
                continue;
            }

            return error.Failure == IdParseFailure.WrongType && error.Found is { } found
                ? new ApiException(
                    PlatformErrors.IdWrongType,
                    $"Expected {kind.KindWithArticle} ID ({kind.Prefix}_...) in '{wireName}', got {found.KindWithArticle} ID ({found.Prefix}_...).",
                    $"Send the ID that starts with {kind.Prefix}_.")
                : new ApiException(
                    PlatformErrors.IdInvalid,
                    $"The value in '{wireName}' is not a valid {kind.Kind} ID.",
                    error.LooksLikeSecret
                        ? "This looks like a secret, not an ID. Never send a key or token where an ID belongs."
                        : $"A {kind.Kind} ID is {kind.Prefix}_ followed by 26 lowercase letters and digits.");
        }

        return null;
    }

    // The wire name is the name in the route template or the query string, not the C# parameter name.
    private static (string WireName, string? Raw) ReadRaw(HttpContext httpContext, IExceptionHandlerFeature feature, ParameterInfo parameter)
    {
        var routeName = parameter.GetCustomAttributes().OfType<IFromRouteMetadata>().FirstOrDefault()?.Name;
        var queryName = parameter.GetCustomAttributes().OfType<IFromQueryMetadata>().FirstOrDefault()?.Name;
        var name = routeName ?? queryName ?? parameter.Name ?? "";

        if (queryName is null && feature.RouteValues?.TryGetValue(name, out var routeValue) == true && routeValue is not null)
        {
            return (name, routeValue.ToString());
        }

        return httpContext.Request.Query.TryGetValue(name, out var values) && values.Count > 0 ? (name, values[0]) : (name, null);
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "A dry run tried to commit.")]
    private static partial void LogDryRunCommit(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "An unhandled exception answered internal.error")]
    private static partial void LogUnhandled(ILogger logger, Exception exception);
}
