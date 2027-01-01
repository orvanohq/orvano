using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>The request's ID and client IP, set by stage 2 for the rest of the pipeline.</summary>
public sealed record RequestContextFeature(RequestId RequestId, IPAddress? ClientIp);

/// <summary>
/// Stage 2: makes the request ID, records it and the client IP in the tenant context, opens a log scope and tags the
/// trace span. In <c>Response.OnStarting</c> it sets <c>Orvano-Request-Id</c>, the security headers and on a tus
/// operation <c>Tus-Resumable</c> (spec 0045), so they
/// survive the exception handler clearing the response.
/// </summary>
internal sealed class RequestContextMiddleware(RequestDelegate next, IOptions<ApiOptions> options, ILogger<RequestContextMiddleware> logger)
{
    public const string ActivityTag = "orvano.request_id";

    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = RequestId.New();
        var clientIp = Normalize(context.Connection.RemoteIpAddress);
        var text = requestId.ToString();

        context.Features.Set(new RequestContextFeature(requestId, clientIp));
        var tenant = context.RequestServices.GetRequiredService<TenantContextHolder>();
        tenant.SetRequest(requestId, clientIp);
        // Spec 0080, AC-2: only the MCP server's in process request carries this feature; no header can set it.
        if (context.Features.Get<InProcess.McpToolCallFeature>() is { } mcpTool)
        {
            tenant.SetMcpTool(mcpTool.Tool);
        }

        Activity.Current?.SetTag(ActivityTag, text);

        var response = context.Response;
        var hsts = options.Value.Hsts;
        response.OnStarting(() =>
        {
            response.Headers[ApiHeaders.RequestId] = text;

            // Spec 0045, AC-1: every answer of a tus operation carries the protocol version, a pipeline refusal included.
            if (MatchedEndpoint(context)?.Metadata.GetMetadata<Conventions.TusMetadata>() is not null)
            {
                response.Headers[ApiHeaders.TusResumable] = ApiHeaders.TusProtocolVersion;
            }
            // Spec 0076: a host branch (tenant pages) sets its own headers.
            if (!ApiPaths.IsConsole(context.Request.Path) && context.Features.Get<HostBranchRequest>() is null)
            {
                SecurityHeaders.Apply(context, hsts);
            }

            return Task.CompletedTask;
        });

        // Spec 0093, AC-6: the scope gains the project once RequestTelemetry.SetProject knows it.
        var scope = new RequestLogScope(text, context.Features.Get<InProcess.McpToolCallFeature>()?.Tool);
        context.Features.Set(scope);

        // Spec 0065, AC-1: the request's tenant log entry, written when the answer is complete, whatever happened.
        var at = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var started = Stopwatch.GetTimestamp();
        var threw = false;
        using (logger.BeginScope(scope))
        {
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch
            {
                threw = true;
                throw;
            }
            finally
            {
                // Spec 0093, AC-6.
                RequestTelemetry.SetOperation(MatchedEndpoint(context)?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName);
                TenantLogCapture.Write(context, requestId, at, started, threw);
            }
        }
    }

    // The exception handler clears the endpoint; its feature keeps the one that failed.
    private static Endpoint? MatchedEndpoint(HttpContext context) =>
        context.GetEndpoint() ?? context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Endpoint;

    internal static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}

/// <summary>The headers every response outside <c>/console</c> carries, each only when the endpoint did not set it.</summary>
internal static class SecurityHeaders
{
    public const string HstsValue = "max-age=31536000";

    public static void Apply(HttpContext context, bool hsts)
    {
        var headers = context.Response.Headers;
        SetIfMissing(headers, "X-Content-Type-Options", "nosniff");
        SetIfMissing(headers, "X-Frame-Options", "DENY");
        SetIfMissing(headers, "Referrer-Policy", "no-referrer");
        SetIfMissing(headers, "Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'");
        SetIfMissing(headers, "Cache-Control", "no-store");

        if (hsts && context.Request.IsHttps && !IsLocal(context.Request.Host.Host))
        {
            SetIfMissing(headers, "Strict-Transport-Security", HstsValue);
        }
    }

    private static void SetIfMissing(IHeaderDictionary headers, string name, string value)
    {
        if (!headers.ContainsKey(name))
        {
            headers[name] = value;
        }
    }

    private static bool IsLocal(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}
