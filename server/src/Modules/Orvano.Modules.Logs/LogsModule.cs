using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Logs.Cleanup;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Persistence;
using Orvano.Modules.Logs.Search;
using Orvano.Modules.Logs.Writing;
using Orvano.Wire.Api;

namespace Orvano.Modules.Logs;

/// <summary>The Logs module's two public entry points (spec 0065).</summary>
public static class LogsModule
{
    /// <summary>
    /// Registers the module: the <c>Logs</c> settings (checked at startup), its context on the <c>logs</c> schema with
    /// <c>logs.entries</c> as a delete table and the partition startup step, the buffer behind <see cref="ITenantLog"/>
    /// and its writer, the search, the <c>logs</c> consumer, the partitions and forget jobs, the <c>logs.*</c> errors and
    /// the <c>Orvano.Logs</c> meter.
    /// </summary>
    public static IServiceCollection AddLogsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<LogsOptions>().BindConfiguration(LogsOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<LogsOptions>, LogsOptionsValidator>();
        services.AddOrvanoDbContext<LogsDbContext>(
            LogsDbContext.Schema,
            deleteTables: [LogsDbContext.Table],
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<LogPartitions>().RunAtStartupAsync(cancellationToken));
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LogsMetrics>();
        services.AddSingleton<LogPartitions>();
        services.AddSingleton<ProjectLogLimits>();
        services.AddSingleton<TenantLogBuffer>();
        services.Replace(ServiceDescriptor.Singleton<ITenantLog>(provider => provider.GetRequiredService<TenantLogBuffer>()));
        services.AddSingleton<TenantLogWriter>();
        services.AddHostedService(provider => provider.GetRequiredService<TenantLogWriter>());
        services.AddSingleton<LogQuery>();
        services.AddSingleton<SearchGate>();
        services.AddEventConsumer<LogsConsumer>();
        services.AddJob<LogsProjectRef, ForgetProjectJob>(LogJobs.ForgetProject);
        services.AddJob<Infrastructure.Pipeline.NoPayload, PartitionsJob>(LogJobs.Partitions);
        services.AddSchedule(LogJobs.Partitions.Kind, LogJobs.PartitionsCron, LogJobs.Partitions, Infrastructure.Pipeline.NoPayload.Value);
        services.AddErrors([.. LogsErrors.All]);
        return services;
    }

    /// <summary>Maps <c>GET /v1/logs</c> and <c>GET /v1/logs/requests/{request_id}</c>, tagged <c>management</c>, in the project the <c>Orvano-Project</c> header names.</summary>
    public static RouteGroupBuilder MapLogsEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var logs = v1.MapGroup("/logs").WithSurface(ApiSurface.Management).RequiresProject();
        LogEndpoints.Map(logs);
        ExplainEndpoint.Map(logs);
        return v1;
    }
}
