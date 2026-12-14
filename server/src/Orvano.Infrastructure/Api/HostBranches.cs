using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Orvano.Infrastructure.Api;

/// <summary>
/// Set on a request a host branch answers (spec 0076): stage 2 applies no API security headers to it, since the branch
/// serves tenant pages and sets its own.
/// </summary>
/// <param name="Name">The branch, such as <c>sites</c>.</param>
public sealed record HostBranchRequest(string Name);

internal sealed record HostBranchRegistration(string Name, Func<HttpContext, bool> Matches, Action<IApplicationBuilder> Configure);

/// <summary>
/// Host branches (spec 0076): a request whose host a module claims leaves the shared pipeline right after stage 1 and runs
/// only stages 2 to 4 (request ID, exception handler, status problems) and the module's own handler. No route, credential,
/// CORS, rate limit stage, idempotency or dry run of <c>/v1</c> ever acts on it.
/// </summary>
public static class HostBranches
{
    /// <summary>
    /// Registers a host branch. <paramref name="matches"/> runs on every request right after forwarded headers, so it must
    /// be cheap and read nothing but the request line and headers.
    /// </summary>
    public static IServiceCollection AddApiHostBranch(this IServiceCollection services, string name, Func<HttpContext, bool> matches,
        Action<IApplicationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddSingleton(new HostBranchRegistration(name, matches, configure));
        return services;
    }
}
