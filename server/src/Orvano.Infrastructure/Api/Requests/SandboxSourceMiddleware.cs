using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Sandbox;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// Reads the source the executor signed for a sandbox's API call (spec 0101, AC-1), so each project's functions and sites
/// count as an address of their own. The header never goes further, and one that does not check out changes nothing.
/// </summary>
internal sealed class SandboxSourceMiddleware(RequestDelegate next, TimeProvider time)
{
    private byte[]? _key;

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (headers.TryGetValue(SandboxSource.Header, out var values))
        {
            headers.Remove(SandboxSource.Header);
            if (values.Count == 1
                && (_key ??= KeyOf(context.RequestServices)) is { } key
                && SandboxSource.TryRead(key, values[0], time.GetUtcNow(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }
        }

        return next(context);
    }

    private static byte[]? KeyOf(IServiceProvider services) =>
        services.GetRequiredService<IOptions<ExecutorOptions>>().Value.Token is { Length: > 0 } token ? SandboxSource.DeriveKey(token) : null;
}
