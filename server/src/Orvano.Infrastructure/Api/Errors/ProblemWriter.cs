using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>
/// The only code that writes a problem body (spec 0006, "Errors"). It writes through <see cref="OrvanoJsonContext"/>,
/// and only for a registered code: an unregistered one is answered as <c>internal.error</c>.
/// </summary>
public sealed partial class ProblemWriter(ErrorCatalog catalog, IOptions<ApiOptions> options, ApiMetrics metrics, ILogger<ProblemWriter> logger)
{
    public const string ContentType = "application/problem+json";
    public const string InternalDetail = "Something went wrong on the server.";

    /// <summary>The writer registered in the request's services.</summary>
    public static ProblemWriter For(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return httpContext.RequestServices.GetRequiredService<ProblemWriter>();
    }

    /// <summary>
    /// Writes the problem as the whole response. A null <paramref name="hint"/> means the definition's default.
    /// Does nothing when the response has already started.
    /// </summary>
    public async Task WriteAsync(
        HttpContext httpContext,
        ErrorDefinition definition,
        string detail,
        string? hint = null,
        IReadOnlyList<FieldError>? errors = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(definition);

        if (!catalog.IsRegistered(definition))
        {
            LogUnregistered(logger, definition.Code);
            (definition, detail, hint, errors, headers) = (PlatformErrors.InternalError, InternalDetail, null, null, null);
        }

        var response = httpContext.Response;
        if (response.HasStarted)
        {
            LogStarted(logger, definition.Code);
            return;
        }

        var problem = new Problem(
            definition.Type,
            definition.Title,
            definition.Status,
            definition.Code,
            detail,
            string.IsNullOrWhiteSpace(hint) ? definition.DefaultHint : hint,
            options.Value.DocsBaseUrl + (definition.DocsPath ?? "/docs/api/errors/#" + definition.Code),
            RequestIdOf(httpContext),
            errors is { Count: > 0 } ? errors : null);

        response.StatusCode = definition.Status;
        httpContext.Features.Set(new ProblemCodeFeature(definition.Code));
        response.ContentType = ContentType;
        response.ContentLength = null;
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            response.Headers[name] = value;
        }

        metrics.Problem(definition.Code);
        await JsonSerializer.SerializeAsync(response.Body, problem, OrvanoJsonContext.Default.Problem, httpContext.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Writes the problem an <see cref="ApiException"/> carries.</summary>
    public Task WriteAsync(HttpContext httpContext, ApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return WriteAsync(httpContext, exception.Definition, exception.Detail, exception.Hint, exception.Errors, exception.Headers);
    }

    private static RequestId RequestIdOf(HttpContext httpContext) =>
        httpContext.Features.Get<RequestContextFeature>()?.RequestId ?? RequestId.New();

    [LoggerMessage(Level = LogLevel.Error, Message = "A problem was written with the unregistered code {Code}; answering internal.error instead")]
    private static partial void LogUnregistered(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The problem {Code} could not be written: the response had already started")]
    private static partial void LogStarted(ILogger logger, string code);
}
