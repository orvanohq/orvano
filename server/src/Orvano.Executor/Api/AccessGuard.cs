using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Api;

/// <summary>
/// The control API's two walls (spec 0053, AC-2): any request whose local or remote address lies in the sandbox subnet
/// pool answers <c>403</c> <c>sandbox.forbidden</c> on every route, <c>/healthz</c> included; every route under
/// <c>/v1/sandbox/</c> also needs the executor token as a bearer token, compared in fixed time.
/// </summary>
internal sealed class AccessGuard(RequestDelegate next, IOptions<ExecutorSettings> options)
{
    private readonly SubnetPool _pool = SubnetPool.Parse(options.Value.Sandbox.SubnetPool);
    private readonly byte[] _token = Encoding.UTF8.GetBytes(options.Value.Token ?? "");

    public async Task InvokeAsync(HttpContext context)
    {
        var local = context.Connection.LocalIpAddress;
        var remote = context.Connection.RemoteIpAddress;
        if ((local is not null && _pool.Contains(local)) || (remote is not null && _pool.Contains(remote)))
        {
            await Problems.WriteAsync(context, SandboxErrors.Forbidden);
            return;
        }

        if (context.Request.Path.StartsWithSegments("/v1/sandbox") && !HasToken(context.Request.Headers.Authorization.ToString()))
        {
            await Problems.WriteAsync(context, SandboxErrors.Unauthorized);
            return;
        }

        await next(context);
    }

    private bool HasToken(string header)
    {
        const string Scheme = "Bearer ";
        if (!header.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        var sent = Encoding.UTF8.GetBytes(header[Scheme.Length..]);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(sent), SHA256.HashData(_token));
    }
}
