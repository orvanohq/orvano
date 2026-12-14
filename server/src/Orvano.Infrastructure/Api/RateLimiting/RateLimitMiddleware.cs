using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.RateLimiting;

/// <summary>The one partitioned limiter for the process. Counters live in memory, per process.</summary>
internal sealed class ApiRateLimiter : IDisposable
{
    public ApiRateLimiter(IOptions<ApiOptions> options, TimeProvider time)
    {
        var settings = options.Value.RateLimits;
        Limiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var (key, tier) = Partition(context);
            var limit = LimitFor(settings, tier);
            return RateLimitPartition.Get(key, _ => new WindowLimiter(limit, settings.Window, time));
        });

        // Spec 0026: a request whose address a forwarding key vouched for also counts against the key, at the server tier.
        Forwarded = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.Get(key, _ => new WindowLimiter(settings.Server, settings.Window, time)));
    }

    public PartitionedRateLimiter<HttpContext> Limiter { get; }

    /// <summary>The <c>forward:&lt;key id&gt;</c> partitions (spec 0026, AC-13).</summary>
    public PartitionedRateLimiter<string> Forwarded { get; }

    public static (string Key, string Tier) Partition(HttpContext context)
    {
        var tenant = context.RequestServices.GetRequiredService<TenantContextHolder>();

        // Spec 0043, AC-15: a file link endpoint reads no credential and counts per address in its own partition.
        if (context.GetEndpoint()?.Metadata.GetMetadata<FileRateLimitMetadata>() is not null)
        {
            return ("files:" + CallerKeys.ForAddress(tenant.ClientIp), Tiers.Files);
        }

        // Spec 0076, AC-11: a site request (and the TLS ask) counts per address in its own partition.
        if (context.Features.Get<SiteRequestRateLimit>() is not null)
        {
            return ("sites:" + CallerKeys.ForAddress(tenant.ClientIp), Tiers.SiteRequests);
        }

        if (!tenant.IsSet)
        {
            // Spec 0062, AC-4: a guest calling a function counts per address in its own partition.
            return context.Features.Get<FunctionCallRateLimit>() is not null
                ? ("functions:" + CallerKeys.ForAddress(tenant.ClientIp), Tiers.FunctionGuests)
                : (CallerKeys.ForAddress(tenant.ClientIp), Tiers.Anonymous);
        }

        var actor = tenant.Actor;
        return actor.Type switch
        {
            ActorType.User or ActorType.Account => ($"{actor.Type.ToName()}:{actor.Id}", Tiers.User),
            ActorType.ApiKey or ActorType.Agent => ($"{actor.Type.ToName()}:{actor.Id}", Tiers.Server),
            // Spec 0062, AC-4: every call of a function shares its function's partition.
            ActorType.Function => ($"function:{actor.Id}", Tiers.Server),
            _ => ("system:-", Tiers.Server),
        };
    }

    public static int LimitFor(RateLimitOptions settings, string tier) => tier switch
    {
        Tiers.Anonymous => settings.Anonymous,
        Tiers.User => settings.User,
        Tiers.Files => settings.FileUrls,
        Tiers.FunctionGuests => settings.FunctionGuests,
        Tiers.SiteRequests => settings.SiteRequests,
        _ => settings.Server,
    };

    public void Dispose()
    {
        Limiter.Dispose();
        Forwarded.Dispose();
    }

    internal static class Tiers
    {
        public const string Anonymous = "anonymous";
        public const string User = "user";
        public const string Server = "server";
        public const string Forward = "forward";
        public const string Files = "files";
        public const string FunctionGuests = "function_guests";
        public const string SiteRequests = "site_requests";
    }
}

/// <summary>
/// Stage 7: under <c>/v1</c>, counts the caller and sets the three <c>RateLimit-*</c> headers in
/// <c>Response.OnStarting</c>; a caller over its limit gets <c>429</c> and the endpoint does not run.
/// </summary>
/// <summary>Marks a <c>/fn</c> request (spec 0062, AC-4), so a guest counts in the <c>function_guests</c> tier.</summary>
public sealed record FunctionCallRateLimit;

/// <summary>Marks a site request or a TLS ask (spec 0076, AC-11), so it counts per address in the <c>site_requests</c> tier.</summary>
public sealed record SiteRequestRateLimit;

/// <summary>
/// The shared rate limit for a route outside <c>/v1</c> that runs its own steps (spec 0062, AC-4): the same limiter, partitions,
/// headers and <c>429</c> as stage 7, counted when the route calls it, after its caller is set on <see cref="TenantContextHolder"/>.
/// </summary>
public interface IRateLimitGate
{
    /// <summary>Counts the request; when refused, writes the <c>429</c> problem and answers false.</summary>
    Task<bool> TryEnterAsync(HttpContext context);
}

internal sealed class RateLimitGate(ApiRateLimiter limiter, IOptions<ApiOptions> options, ApiMetrics metrics) : IRateLimitGate
{
    public async Task<bool> TryEnterAsync(HttpContext context)
    {
        var settings = options.Value.RateLimits;
        if (!settings.Enabled)
        {
            return true;
        }

        using var lease = limiter.Limiter.AttemptAcquire(context);
        var (_, tier) = ApiRateLimiter.Partition(context);
        var limit = ApiRateLimiter.LimitFor(settings, tier);
        var window = lease as WindowLease;
        var remaining = window?.Remaining ?? 0;
        var reset = window?.ResetSeconds ?? (int)Math.Ceiling(settings.Window.TotalSeconds);

        var response = context.Response;
        response.OnStarting(() =>
        {
            response.Headers[ApiHeaders.RateLimitLimit] = limit.ToString(CultureInfo.InvariantCulture);
            response.Headers[ApiHeaders.RateLimitRemaining] = remaining.ToString(CultureInfo.InvariantCulture);
            response.Headers[ApiHeaders.RateLimitReset] = reset.ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        });

        if (!lease.IsAcquired)
        {
            metrics.RateLimitRejected(tier);
            var seconds = (int)Math.Ceiling(settings.Window.TotalSeconds);
            await ProblemWriter.For(context).WriteAsync(context, PlatformErrors.RateLimitExceeded,
                $"This caller may send {limit} requests per {seconds} seconds.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = reset.ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
            return false;
        }

        if (context.Features.Get<ForwardedClientIp>() is { } forwarded)
        {
            using var forwardLease = limiter.Forwarded.AttemptAcquire($"forward:{forwarded.KeyId}");
            if (!forwardLease.IsAcquired)
            {
                metrics.RateLimitRejected(ApiRateLimiter.Tiers.Forward);
                var seconds = (int)Math.Ceiling(settings.Window.TotalSeconds);
                var forwardReset = (forwardLease as WindowLease)?.ResetSeconds ?? seconds;
                await ProblemWriter.For(context).WriteAsync(context, PlatformErrors.RateLimitExceeded,
                    $"Requests forwarded with one forwarding key may number {settings.Server} per {seconds} seconds.",
                    headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = forwardReset.ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
                return false;
            }
        }

        return true;
    }
}

internal sealed class RateLimitMiddleware(RequestDelegate next, RateLimitGate gate)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!ApiPaths.IsV1(context.Request.Path) || await gate.TryEnterAsync(context).ConfigureAwait(false))
        {
            await next(context).ConfigureAwait(false);
        }
    }
}
