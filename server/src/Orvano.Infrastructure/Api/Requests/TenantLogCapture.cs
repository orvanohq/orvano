using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// The project a request's tenant log entry goes to (spec 0065, AC-1). Set only by the Projects stage when it resolved the
/// project (<c>Found</c>, any caller), by <c>/fn</c> after it found the project in its path and by the realtime upgrade after
/// it found the project in its query; the capture reads nothing else.
/// </summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Guest">
/// The request was served as a guest without setting the tenant context (<c>/fn</c>), so its entry names an
/// <c>anonymous</c> caller.
/// </param>
public sealed record TenantLogProject(ProjectId ProjectId, bool Guest = false);

/// <summary>The <c>code</c> of the problem the request was answered with, set by <c>ProblemWriter</c> (spec 0065).</summary>
public sealed record ProblemCodeFeature(string Code);

/// <summary>The counter when the Usage module is not registered: counts go nowhere.</summary>
internal sealed class NoUsageCounter : IUsageCounter
{
    public void Request(ProjectId projectId, int status, DateTimeOffset at)
    {
    }

    public void FunctionRun(ProjectId projectId, bool failed, DateTimeOffset at)
    {
    }
}

/// <summary>An <see cref="ITenantLog"/> that drops everything, for a host without the Logs module.</summary>
internal sealed class NoTenantLog : ITenantLog
{
    public void Write(TenantLogEntry entry)
    {
    }

    public void CountRateLimited(ProjectId projectId)
    {
    }
}

/// <summary>
/// Builds a request's tenant log entry when its answer is complete (spec 0065, AC-1), from typed values only: the method,
/// the endpoint's route template and operation name, the status, the duration, the problem code and the caller. Called by
/// stage 2 in a <c>finally</c>.
/// </summary>
internal static class TenantLogCapture
{
    /// <summary>What a client that went away before the answer started is recorded as.</summary>
    public const int ClientClosed = 499;

    // The stream takes entries from the start of yesterday (UTC) on, which is never less than this ago.
    private static readonly TimeSpan OldestStart = TimeSpan.FromDays(1);

    public static void Write(HttpContext context, RequestId requestId, DateTimeOffset at, long startedTimestamp, bool threw)
    {
        // The exception handler clears the endpoint before it answers; its feature keeps the one that failed.
        var matched = context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint;
        if (context.Features.Get<TenantLogProject>() is not { } project || matched is not RouteEndpoint endpoint)
        {
            return;
        }

        var operation = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        var response = context.Response;
        var code = context.Features.Get<ProblemCodeFeature>()?.Code;
        int status;
        if (threw && !response.HasStarted)
        {
            (status, code) = (500, PlatformErrors.InternalError.Code);
        }
        else if (context.RequestAborted.IsCancellationRequested && !response.HasStarted)
        {
            status = ClientClosed;
        }
        else
        {
            status = response.StatusCode;
        }

        // Spec 0084, AC-1: app traffic counts in the hour it ended, whatever its status, before the log's own skips (its 429 branch, a host
        // without the Logs module, the log reads, which are management requests anyway).
        var ended = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        if (CountsAsAppTraffic(endpoint))
        {
            context.RequestServices.GetService<IUsageCounter>()?.Request(project.ProjectId, status, ended);
        }

        if (TenantLogEntry.ReadsStream(operation))
        {
            return;
        }

        var log = context.RequestServices.GetService<ITenantLog>();
        if (log is null)
        {
            return;
        }

        if (status == 429 && code == PlatformErrors.RateLimitExceeded.Code)
        {
            log.CountRateLimited(project.ProjectId);
            return;
        }

        var tenant = context.RequestServices.GetService<TenantContextHolder>();
        var actor = tenant is { IsSet: true } ? tenant.Actor : null;

        // A socket can be open for longer than the stream looks back: its entry then stands at its end.
        if (ended - at > OldestStart)
        {
            at = ended;
        }

        var duration = (long)Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
        log.Write(TenantLogEntry.Request(project.ProjectId, at, requestId, context.Request.Method, RouteOf(endpoint), operation, status,
            duration, code, actor?.Type ?? (project.Guest ? ActorType.Anonymous : null), actor?.Id));
    }

    // client and server endpoints, and the routes marked .CountsAsAppRequest() (/fn); never management.
    private static bool CountsAsAppTraffic(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface is ApiSurface.Client or ApiSurface.Server
        || endpoint.Metadata.GetMetadata<UsageCountedMetadata>() is not null;

    // A group's root route ends in "/" ("/v1/api_keys/"); the entry names it as the contract does.
    private static string RouteOf(RouteEndpoint endpoint)
    {
        var route = endpoint.RoutePattern.RawText ?? "";
        return route.Length > 1 ? route.TrimEnd('/') : route;
    }
}
