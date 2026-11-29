using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Errors;

/// <summary>
/// Turns a failed parameter binding into problem+json (spec 0005, "Binding"): an ID of the wrong kind answers
/// <c>id.wrong_type</c>, a value that is no ID answers <c>id.invalid</c>, and any other bad request answers
/// <c>request.invalid</c> with its own status. The response never repeats the value that was sent. Feature 8 folds
/// this into the shared error pipeline.
/// </summary>
public sealed class OrvanoExceptionHandler : IExceptionHandler
{
    private const string TypeBase = "https://orvano.dev/errors/";

    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not BadHttpRequestException badRequest)
        {
            return false;
        }

        var problem = FindIdProblem(httpContext) ?? new Problem(
            badRequest.StatusCode,
            "request.invalid",
            "Invalid request",
            "The request could not be read.",
            "Check the route, query string and body against the API reference.");

        await WriteAsync(httpContext, problem, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static Problem? FindIdProblem(HttpContext httpContext)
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
                ? new Problem(
                    StatusCodes.Status400BadRequest,
                    "id.wrong_type",
                    "Wrong kind of ID",
                    $"Expected {kind.KindWithArticle} ID ({kind.Prefix}_...) in '{wireName}', got {found.KindWithArticle} ID ({found.Prefix}_...).",
                    $"Send the ID that starts with {kind.Prefix}_.")
                : new Problem(
                    StatusCodes.Status400BadRequest,
                    "id.invalid",
                    "Invalid ID",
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

    private static async Task WriteAsync(HttpContext httpContext, Problem problem, CancellationToken cancellationToken)
    {
        var response = httpContext.Response;
        response.StatusCode = problem.Status;
        response.ContentType = "application/problem+json";

        await using var writer = new Utf8JsonWriter(response.Body);
        writer.WriteStartObject();
        writer.WriteString("type", TypeBase + problem.Code);
        writer.WriteString("title", problem.Title);
        writer.WriteNumber("status", problem.Status);
        writer.WriteString("code", problem.Code);
        writer.WriteString("detail", problem.Detail);
        writer.WriteString("hint", problem.Hint);
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record Problem(int Status, string Code, string Title, string Detail, string Hint);
}
