using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Usage.Cleanup;
using Orvano.Modules.Usage.Counting;
using Orvano.Modules.Usage.Measuring;
using Orvano.Modules.Usage.Persistence;
using Orvano.Modules.Usage.Reading;
using Orvano.Wire.Api;

namespace Orvano.Modules.Usage;

/// <summary>The Usage module's two public entry points (spec 0084).</summary>
public static class UsageModule
{
    /// <summary>
    /// Registers the module: the <c>Usage</c> settings (checked at startup), its context on the <c>usage</c> schema (full rights on
    /// both tables), the buffer behind <see cref="IUsageCounter"/> and its flusher, the reads, the
    /// <c>usage_projects</c> consumer, the measure, trim and forget jobs and their schedules, and the <c>Orvano.Usage</c> meter.
    /// </summary>
    public static IServiceCollection AddUsageModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<UsageOptions>().BindConfiguration(UsageOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<UsageOptions>, UsageOptionsValidator>();
        // Full rights on both tables: the flush and the measure upsert (insert or update), the trim and the forget delete.
        services.AddOrvanoDbContext<UsageDbContext>(UsageDbContext.Schema);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<UsageMetrics>();
        services.AddSingleton<UsageBuffer>();
        services.Replace(ServiceDescriptor.Singleton<IUsageCounter>(provider => provider.GetRequiredService<UsageBuffer>()));
        services.AddSingleton<UsageFlusher>();
        services.AddHostedService(provider => provider.GetRequiredService<UsageFlusher>());
        services.AddSingleton<UsageStore>();
        services.AddEventConsumer<UsageConsumer>();
        services.AddJob<NoPayload, MeasureJob>(UsageJobs.Measure);
        services.AddSchedule(UsageJobs.Measure.Kind, UsageJobs.MeasureCron, UsageJobs.Measure, NoPayload.Value);
        services.AddJob<NoPayload, TrimJob>(UsageJobs.Trim);
        services.AddSchedule(UsageJobs.Trim.Kind, UsageJobs.TrimCron, UsageJobs.Trim, NoPayload.Value);
        services.AddJob<UsageProjectRef, ForgetProjectJob>(UsageJobs.ForgetProject);
        return services;
    }

    /// <summary>Maps <c>GET /v1/usage</c> (in the project the <c>Orvano-Project</c> header names) and <c>GET /v1/usage/projects</c>, tagged <c>management</c>.</summary>
    public static RouteGroupBuilder MapUsageEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        UsageEndpoints.Map(v1.MapGroup("/usage").WithSurface(ApiSurface.Management));
        return v1;
    }
}
