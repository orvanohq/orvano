using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// CORS on <c>/fn</c> (spec 0062, AC-21): <c>orvano</c> answers a preflight itself, allowing an origin only when it equals one
/// of the project's web platform origins exactly (<see cref="IProjectDirectory.IsRegisteredWebOrigin"/>, the match <c>/v1</c>
/// uses), every method, the requested headers, no credentials. A refused origin and an unknown project get a bare <c>204</c>.
/// </summary>
internal static class CallCors
{
    public const int MaxRequestedHeaders = 32;

    /// <summary>Whether the request is a preflight: <c>OPTIONS</c> with <c>Origin</c> and <c>Access-Control-Request-Method</c>.</summary>
    public static bool IsPreflight(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return HttpMethods.IsOptions(request.Method) && request.Headers.Origin.Count == 1 && request.Headers.AccessControlRequestMethod.Count >= 1;
    }

    public static void AnswerPreflight(HttpContext context, IProjectDirectory directory, ProjectId projectId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(directory);
        var response = context.Response;
        response.StatusCode = StatusCodes.Status204NoContent;
        var origin = context.Request.Headers.Origin.ToString();
        if (!directory.IsRegisteredWebOrigin(projectId, origin))
        {
            return;
        }

        var requested = context.Request.Headers.AccessControlRequestHeaders.ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (requested.Length > MaxRequestedHeaders || requested.Any(h => !CallHeaders.IsToken(h)))
        {
            return;
        }

        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.AccessControlAllowMethods = context.Request.Headers.AccessControlRequestMethod.ToString();
        if (requested.Length > 0)
        {
            response.Headers.AccessControlAllowHeaders = string.Join(", ", requested);
        }

        response.Headers.AccessControlMaxAge = "600";
        response.Headers.Vary = "Origin";
    }

    /// <summary>Adds the CORS headers to an answer for an allowed origin, and <c>Vary: Origin</c> to every one, so a cache keeps them apart.</summary>
    public static void AddToAnswer(HttpContext context, IProjectDirectory directory, ProjectId projectId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(directory);
        var response = context.Response;
        response.Headers.Vary = response.Headers.Vary.Count == 0 ? "Origin" : response.Headers.Vary + ", Origin";
        if (context.Request.Headers.Origin is not { Count: 1 } origin || !directory.IsRegisteredWebOrigin(projectId, origin.ToString()))
        {
            return;
        }

        response.Headers.AccessControlAllowOrigin = origin.ToString();
        response.Headers.AccessControlExposeHeaders = "*";
    }
}
