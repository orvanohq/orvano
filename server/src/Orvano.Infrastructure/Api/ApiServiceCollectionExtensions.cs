using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Events;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api;

/// <summary>The named stages later features fill (spec 0006, "The pipeline"; spec 0012 adds CORS).</summary>
public enum ApiStage
{
    /// <summary>Stage 6: reads a session, a key or a token and sets the caller.</summary>
    Identify,

    /// <summary>Stage 8: refuses a caller. Runs after the rate limit, so a refused caller still counts.</summary>
    Authorize,

    /// <summary>
    /// Stage 5a, between routing and <see cref="Identify"/> (spec 0012): CORS. A preflight ends here; the policy for a
    /// <c>client</c> endpoint comes from the Projects module.
    /// </summary>
    Cors,
}

internal sealed record ApiStageRegistration(ApiStage Stage, Action<IApplicationBuilder> Configure, int Order);

internal sealed record V1EndpointRegistration(Action<RouteGroupBuilder> Map);

/// <summary>Registers the API conventions of spec 0006.</summary>
public static class ApiServiceCollectionExtensions
{
    /// <summary>
    /// Registers the shared pipeline's services: the <c>Api</c> settings (checked at startup), the error catalog with
    /// the platform codes, the problem writer and exception handler, the HTTP JSON rules, forwarded headers, the rate
    /// limiter, idempotency with its sweep, the dry run context, and the contract (spec 0007). Turns off Kestrel's
    /// <c>Server</c> header.
    /// </summary>
    public static IServiceCollection AddOrvanoApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<ApiOptions>().Bind(configuration.GetSection(ApiOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ApiOptions>, ApiOptionsValidator>();
        services.AddOptions<PublicUrlOptions>().Bind(configuration.GetSection(ApiOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PublicUrlOptions>, PublicUrlOptionsValidator>();
        services.AddSingleton<PublicUrl>();
        services.AddSingleton<ConsoleHost>();
        // Spec 0093, AC-7: whether the request metric carries the project.
        services.AddOptions<Requests.RequestTelemetryOptions>().Bind(configuration.GetSection(Requests.RequestTelemetryOptions.Section)).ValidateOnStart();

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ApiMetrics>();
        services.AddKeyedSingleton(Access.RejectionLimiter.Cookies, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.ApiKeys, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.UserTokens, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.AccountTokens, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.CliTokens, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.AgentTokens, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(Access.RejectionLimiter.OAuthCodes, (provider, _) => new Access.RejectionLimiter(provider.GetRequiredService<TimeProvider>()));
        services.AddErrors([.. PlatformErrors.All]);
        services.AddSingleton(provider => new ErrorCatalog(provider.GetServices<ErrorRegistration>()));
        services.AddSingleton<ProblemWriter>();
        services.TryAddSingleton<ITenantLog, NoTenantLog>();
        services.TryAddSingleton<IUsageCounter, NoUsageCounter>();

        // AddProblemDetails stays: UseExceptionHandler without a path needs IProblemDetailsService. Its writer is never reached.
        services.AddProblemDetails();
        services.AddExceptionHandler<OrvanoExceptionHandler>();
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        services.ConfigureHttpJsonOptions(options => HttpJsonRules.Apply(options.SerializerOptions));
        services.Configure<KestrelServerOptions>(options => options.AddServerHeader = false);

        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ApiOptions>>((forwarded, api) =>
        {
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            forwarded.ForwardLimit = api.Value.ForwardLimit;
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            foreach (var range in api.Value.EffectiveTrustedProxies)
            {
                if (System.Net.IPNetwork.TryParse(range, out var network))
                {
                    forwarded.KnownIPNetworks.Add(network);
                }
            }
        });

        services.TryAddSingleton<Outbound.IOutboundDns, Outbound.SystemOutboundDns>();
        services.AddSingleton<Requests.ProxyHosts>();
        services.AddOptions<Outbound.OutboundOptions>().BindConfiguration(Outbound.OutboundOptions.Section)
            .Configure<IOptions<PublicUrlOptions>>((outbound, publicUrl) =>
            {
                if (PublicUrl.TryNormalize(publicUrl.Value.PublicUrl, out var origin, out _))
                {
                    outbound.AddOwnHost(new Uri(origin).IdnHost);
                }

                // Spec 0105, AC-12: the console's own host is this server too.
                if (!string.IsNullOrWhiteSpace(publicUrl.Value.ConsoleUrl) && PublicUrl.TryNormalize(publicUrl.Value.ConsoleUrl, out var console, out _))
                {
                    outbound.AddOwnHost(new Uri(console).IdnHost);
                }
            })
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<Outbound.OutboundOptions>, Outbound.OutboundOptionsValidator>();
        services.TryAddSingleton<Outbound.OwnAddresses>();

        services.AddSingleton<ApiRateLimiter>();
        services.AddSingleton<RateLimitGate>();
        services.AddSingleton<IRateLimitGate>(provider => provider.GetRequiredService<RateLimitGate>());

        services.AddSingleton<IdempotencyStore>();
        services.TryAddScoped<IdempotencyClaim>();
        services.TryAddSingleton<IIdempotencyFaults, NoIdempotencyFaults>();
        services.AddHostedService<IdempotencySweepService>();

        services.AddDryRunContext();
        services.AddHttpContextAccessor();
        services.AddSingleton<Permissions.PermissionsMetrics>();
        services.AddScoped<Permissions.ICallerDatabase, Permissions.CallerDatabase>();
        services.AddOrvanoContract();

        // Spec 0035: requests the MCP server runs through the same pipeline, inside the process.
        services.AddHttpContextAccessor();
        services.AddSingleton<InProcess.InProcessApi>();
        return services;
    }

    /// <summary>Registers a module's error definitions. Startup stops on a bad or repeated code.</summary>
    public static IServiceCollection AddErrors(this IServiceCollection services, params ErrorDefinition[] definitions)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new ErrorRegistration(definitions));
        return services;
    }

    /// <summary>
    /// Adds middleware to a named stage. Within a stage, middleware runs by <paramref name="order"/>, lowest first, then
    /// in registration order. The Auth module's stages use 100, so a test stage at the default 0 runs before them.
    /// </summary>
    public static IServiceCollection AddApiStage(this IServiceCollection services, ApiStage stage, Action<IApplicationBuilder> configure, int order = 0)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddSingleton(new ApiStageRegistration(stage, configure, order));
        return services;
    }

    /// <summary>Registers extra endpoints that <c>MapV1</c> maps into the <c>/v1</c> group, behind the real pipeline.</summary>
    public static IServiceCollection AddV1Endpoints(this IServiceCollection services, Action<RouteGroupBuilder> map)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(map);
        services.AddSingleton(new V1EndpointRegistration(map));
        return services;
    }

    /// <summary>The scoped dry run context and the raw commit point. Safe to call twice.</summary>
    internal static IServiceCollection AddDryRunContext(this IServiceCollection services)
    {
        services.TryAddScoped<DryRunContext>();
        services.TryAddScoped<IDryRunContext>(provider => provider.GetRequiredService<DryRunContext>());
        services.TryAddScoped<ChangeCommitter>();
        services.TryAddSingleton<IPipelineSignals, PipelineSignals>();
        services.TryAddScoped<CommitSignals>();
        services.TryAddScoped<IdempotencyClaim>();
        return services;
    }
}
