using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.InProcess;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;
using Orvano.Wire.Mcp;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// The <c>/mcp</c> gate (spec 0035, "MCP surface"), a stage in <c>Identify</c> at order 10 that acts only on a request
/// routed to <c>/mcp</c>. In order: enabled, method, origin, size, token form, token check, readable text. A request it lets through
/// carries a checked agent token in <see cref="McpCallerState"/>.
/// </summary>
internal sealed class McpGate(RequestDelegate next, IOptionsMonitor<AiOptions> options, PublicUrl publicUrl, InProcessApi api)
{
    /// <summary>The value of <c>WWW-Authenticate</c> on a refused <c>/mcp</c> request with OAuth off.</summary>
    public const string Challenge = "Bearer realm=\"orvano\"";

    /// <summary>
    /// The challenge on a <c>401</c> (spec 0063, AC-3): with OAuth on, the protected resource metadata and the default
    /// scopes, and <c>error="invalid_token"</c> first for a refused token; with it off, spec 0035's challenge, or
    /// <paramref name="relayed"/> as the token check sent it.
    /// </summary>
    public static string? ChallengeFor(AiOptions settings, string origin, bool invalidToken, string? relayed)
    {
        if (!OAuth.OAuthEndpoints.IsEnabled(settings))
        {
            return invalidToken ? relayed : Challenge;
        }

        var challenge = $"realm=\"orvano\", resource_metadata=\"{origin}{OAuth.OAuthEndpoints.ResourceMetadataMcpPath}\", scope=\"{OAuth.OAuthScopes.McpDefault}\"";
        return invalidToken ? $"Bearer error=\"invalid_token\", {challenge}" : $"Bearer {challenge}";
    }

    private const string TokenOperation = "agent_token.get_current";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!ApiPaths.IsMcp(context.Request.Path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // Turned off, /mcp answers 404 to every method, before routing could answer 405.
        var settings = options.CurrentValue.Mcp;
        var writer = ProblemWriter.For(context);
        if (!settings.Enabled)
        {
            context.SetEndpoint(null);
            await writer.WriteAsync(context, PlatformErrors.RouteNotFound, $"No route matches {context.Request.Method} {context.Request.Path}.").ConfigureAwait(false);
            return;
        }

        if (!IsMcpEndpoint(context))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // GET and DELETE fall through to the SDK, which answers 405 in stateless mode.
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var origin = context.Request.Headers[HeaderNames.Origin].ToString();
        if (origin.Length > 0 && !IsAllowedOrigin(origin, settings))
        {
            await writer.WriteAsync(context, McpErrors.OriginForbidden, "This origin may not call the MCP endpoint.").ConfigureAwait(false);
            return;
        }

        if (await BufferAsync(context, settings.MaxRequestBytes).ConfigureAwait(false) is not { } message)
        {
            await writer.WriteAsync(context, PlatformErrors.RequestTooLarge, $"The body is over the limit of {settings.MaxRequestBytes} bytes.").ConfigureAwait(false);
            return;
        }

        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization.ToString() is not { } value || !value.StartsWith("Bearer ora_", StringComparison.Ordinal))
        {
            await writer.WriteAsync(context, McpErrors.AgentTokenRequired, "Send an agent token as Authorization: Bearer ora_....",
                headers: new Dictionary<string, string> { [HeaderNames.WWWAuthenticate] = ChallengeFor(options.CurrentValue, publicUrl.Origin, false, null)! }).ConfigureAwait(false);
            return;
        }

        var answer = await api.SendAsync(context, new InProcessRequest(TokenOperation, HttpMethods.Get, "/v1/agent_token", QueryString.Empty, null,
            McpHeaders.For(context), MaxResponseBytes: null), context.RequestAborted).ConfigureAwait(false);
        if (answer.Status != StatusCodes.Status200OK || JsonNode.Parse(answer.Body) is not JsonObject token)
        {
            await RelayAsync(context, answer, options.CurrentValue, publicUrl.Origin).ConfigureAwait(false);
            return;
        }

        // The SDK reads the params only inside a handler, where text nobody can read would come out as our own error.
        if (HoldsUnreadableText(message))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.Body.WriteAsync(UnreadableText, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        context.RequestServices.GetRequiredService<McpCallerState>().Set(token);
        await next(context).ConfigureAwait(false);
    }

    // The answer the SDK gives a body that is not JSON.
    private static readonly byte[] UnreadableText =
        """{"error":{"code":-32600,"message":"Bad Request: The POST body did not contain a valid JSON-RPC message: a string or a name holds half a surrogate pair or bytes that are not UTF-8."},"id":null,"jsonrpc":"2.0"}"""u8.ToArray();

    // False for a body that is not JSON at all, which the SDK refuses itself.
    private static bool HoldsUnreadableText(byte[] message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            return !JsonText.IsWhole(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsMcpEndpoint(HttpContext context) =>
        ApiPaths.IsMcp(context.Request.Path)
        && context.GetEndpoint() is RouteEndpoint endpoint
        && string.Equals("/" + (endpoint.RoutePattern.RawText ?? "").Trim('/'), ApiPaths.Mcp, StringComparison.OrdinalIgnoreCase);

    private bool IsAllowedOrigin(string origin, McpOptions settings)
    {
        if (McpOrigins.Normalize(origin) is not { } normalized)
        {
            return false;
        }

        return string.Equals(normalized, McpOrigins.Normalize(publicUrl.Origin), StringComparison.OrdinalIgnoreCase)
            || settings.AllowedOrigins.Any(allowed => string.Equals(normalized, McpOrigins.Normalize(allowed), StringComparison.OrdinalIgnoreCase));
    }

    // Reads the whole body into memory before the SDK parses it, so a body over the cap is refused whether or not it
    // sent Content-Length. Null when it is over.
    private static async Task<byte[]?> BufferAsync(HttpContext context, int limit)
    {
        var request = context.Request;
        if (request.ContentLength > limit)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        var body = buffer.ToArray();
        request.Body = new MemoryStream(body, writable: false);
        return body;
    }

    // The token check's refusal goes back as the /mcp answer: its status, problem body and the headers a client acts on.
    // A 401's challenge is replaced, never merged (spec 0063, AC-3); no other status carries one.
    private static async Task RelayAsync(HttpContext context, InProcessResponse answer, AiOptions settings, string origin)
    {
        var response = context.Response;
        response.StatusCode = answer.Status;
        if (answer.Headers.TryGetValue(HeaderNames.RetryAfter, out var retryAfter))
        {
            response.Headers[HeaderNames.RetryAfter] = retryAfter;
        }

        if (answer.Status == StatusCodes.Status401Unauthorized)
        {
            var relayed = answer.Headers.TryGetValue(HeaderNames.WWWAuthenticate, out var header) ? header.ToString() : null;
            if (ChallengeFor(settings, origin, true, relayed) is { } challenge)
            {
                response.Headers[HeaderNames.WWWAuthenticate] = challenge;
            }
        }

        if (answer.ContentType is { } type)
        {
            response.ContentType = type;
        }

        // The problem names the outer request, the one the caller can quote, not the in process check.
        var body = answer.Body;
        if (context.Features.Get<RequestContextFeature>() is { } outer && JsonNode.Parse(body) is JsonObject problem && problem.ContainsKey("request_id"))
        {
            problem["request_id"] = outer.RequestId.ToString();
            body = JsonSerializer.SerializeToUtf8Bytes(problem, McpJson.Default.JsonObject);
        }

        await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }
}

/// <summary>The headers an in process request carries from <c>/mcp</c> (spec 0035, "Argument and header rules"): an allow list.</summary>
internal static class McpHeaders
{
    public static IReadOnlyList<KeyValuePair<string, string>> For(HttpContext outer, string? idempotencyKey = null, bool dryRun = false)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new(HeaderNames.Authorization, outer.Request.Headers.Authorization.ToString()),
            new(HeaderNames.Accept, "application/json"),
        };
        if (outer.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent)
        {
            headers.Add(new(HeaderNames.UserAgent, agent));
        }

        if (dryRun)
        {
            headers.Add(new(ApiHeaders.DryRun, "true"));
        }

        if (idempotencyKey is not null)
        {
            headers.Add(new(ApiHeaders.IdempotencyKey, idempotencyKey));
        }

        return headers;
    }
}
