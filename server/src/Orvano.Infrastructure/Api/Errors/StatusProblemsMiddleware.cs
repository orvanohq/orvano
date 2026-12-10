using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>
/// Stage 4: after the rest of the pipeline returns, turns an error response with no body into a problem. 401, 403,
/// 404, 405 and 415 map to their codes; any other such status is a bug, logged and answered as <c>internal.error</c>.
/// Paths under <c>/console</c> and aborted requests are skipped.
/// </summary>
internal sealed partial class StatusProblemsMiddleware(RequestDelegate next, ILogger<StatusProblemsMiddleware> logger)
{
    private const int ClientClosedRequest = 499;

    public async Task InvokeAsync(HttpContext context)
    {
        await next(context).ConfigureAwait(false);

        var response = context.Response;
        if (response.HasStarted
            || response.StatusCode < 400
            || !string.IsNullOrEmpty(response.ContentType)
            || ApiPaths.IsConsole(context.Request.Path)
            || context.RequestAborted.IsCancellationRequested
            || response.StatusCode == ClientClosedRequest)
        {
            return;
        }

        var writer = ProblemWriter.For(context);
        var request = context.Request;
        switch (response.StatusCode)
        {
            case StatusCodes.Status401Unauthorized:
                await writer.WriteAsync(context, PlatformErrors.AuthRequired, "This call needs a signed in caller.",
                    headers: new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer" }).ConfigureAwait(false);
                break;
            case StatusCodes.Status403Forbidden:
                await writer.WriteAsync(context, PlatformErrors.AuthForbidden, "The caller may not do this.").ConfigureAwait(false);
                break;
            case StatusCodes.Status404NotFound:
                await writer.WriteAsync(context, PlatformErrors.RouteNotFound, $"No route matches {request.Method} {request.Path}.").ConfigureAwait(false);
                break;
            // The framework answers a body of the wrong content type with a bare 415, not an exception.
            case StatusCodes.Status415UnsupportedMediaType:
                await writer.WriteAsync(context, PlatformErrors.UnsupportedMediaType, "The body's Content-Type is not one this operation accepts: JSON, or multipart/form-data for an upload.").ConfigureAwait(false);
                break;
            case StatusCodes.Status405MethodNotAllowed:
                await writer.WriteAsync(context, PlatformErrors.MethodNotAllowed, $"The path {request.Path} does not allow {request.Method}.").ConfigureAwait(false);
                break;
            default:
                LogUnmapped(logger, response.StatusCode, request.Method, request.Path.Value ?? "");
                await writer.WriteAsync(context, PlatformErrors.InternalError, ProblemWriter.InternalDetail).ConfigureAwait(false);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The status {Status} on {Method} {Path} had no body and no problem code; answering internal.error")]
    private static partial void LogUnmapped(ILogger logger, int status, string method, string path);
}
