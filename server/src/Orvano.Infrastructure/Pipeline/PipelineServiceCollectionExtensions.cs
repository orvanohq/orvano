using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Scheduling;

namespace Orvano.Infrastructure.Pipeline;

/// <summary>Registers the event pipeline (spec 0008): the relay, the consumers, the job queue and the scheduler.</summary>
public static class PipelineServiceCollectionExtensions
{
    /// <summary>
    /// Registers the pipeline's settings (each checked at startup, an error names the setting), the log reader, the job
    /// queue, the scheduler, the admin service, the two cleanup kinds with their schedules, and one hosted service that
    /// runs the relay, the consumers, the job runner and the scheduler. Call it once, after <c>AddOrvanoDatabase</c>.
    /// </summary>
    public static IServiceCollection AddOrvanoPipeline(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<EventsOptions>()
            .Bind(configuration.GetSection(EventsOptions.Section))
            .Validate(o => Between(o.PollInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(1)), Range("Events:PollInterval", "00:00:00.1", "00:01:00"))
            .Validate(o => o.RelayBatchSize is >= 1 and <= 5000, Range("Events:RelayBatchSize", "1", "5000"))
            .Validate(o => o.ConsumerBatchSize is >= 1 and <= 2000, Range("Events:ConsumerBatchSize", "1", "2000"))
            .Validate(o => o.ConsumerMaxAttempts is >= 1 and <= 20, Range("Events:ConsumerMaxAttempts", "1", "20"))
            .Validate(o => Between(o.Retention, TimeSpan.FromMinutes(5), TimeSpan.FromDays(30)), Range("Events:Retention", "00:05:00", "30.00:00:00"))
            .Validate(o => Between(o.DeadRetention, TimeSpan.FromHours(1), TimeSpan.FromDays(90)), Range("Events:DeadRetention", "01:00:00", "90.00:00:00"))
            .ValidateOnStart();

        services.AddOptions<JobsOptions>()
            .Bind(configuration.GetSection(JobsOptions.Section))
            .Validate(o => o.Concurrency is >= 1 and <= 64, Range("Jobs:Concurrency", "1", "64"))
            .Validate(o => Between(o.PollInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(1)), Range("Jobs:PollInterval", "00:00:00.1", "00:01:00"))
            .Validate(o => Between(o.Lease, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10)), Range("Jobs:Lease", "00:00:10", "00:10:00"))
            .Validate(o => Between(o.ShutdownGrace, TimeSpan.Zero, TimeSpan.FromMinutes(5)), Range("Jobs:ShutdownGrace", "00:00:00", "00:05:00"))
            .Validate(o => Between(o.DeadRetention, TimeSpan.FromHours(1), TimeSpan.FromDays(90)), Range("Jobs:DeadRetention", "01:00:00", "90.00:00:00"))
            .ValidateOnStart();

        services.AddOptions<SchedulerOptions>()
            .Bind(configuration.GetSection(SchedulerOptions.Section))
            .Validate(o => Between(o.PollInterval, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(1)), Range("Scheduler:PollInterval", "00:00:00.1", "00:01:00"))
            .ValidateOnStart();

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPipelineSignals, PipelineSignals>();
        services.TryAddScoped<CommitSignals>();
        services.TryAddSingleton<PipelineMetrics>();
        services.TryAddSingleton<JobJitter>();
        services.TryAddSingleton(provider => new JobRegistry(provider.GetServices<JobRegistration>()));
        services.TryAddSingleton(provider => new ConsumerRegistry(provider.GetServices<EventConsumerRegistration>(), provider.GetRequiredService<IServiceScopeFactory>()));
        services.TryAddSingleton(provider => new CodeSchedules(provider.GetServices<CodeSchedule>(), provider.GetRequiredService<JobRegistry>()));
        services.TryAddSingleton<IEventLog, EventLog>();
        services.TryAddSingleton<IPipelineAdmin, PipelineAdmin>();
        services.TryAddScoped<JobQueue>();
        services.TryAddScoped<IJobQueue>(provider => provider.GetRequiredService<JobQueue>());
        services.TryAddScoped<IScheduler, Scheduler>();

        services.TryAddSingleton<OutboxRelayService>();
        services.TryAddSingleton<EventConsumerService>();
        services.TryAddSingleton<JobRunnerService>();
        services.TryAddSingleton<SchedulerService>();
        services.AddHostedService<PipelineHost>();

        services.AddJob<NoPayload, TrimEventsHandler>(PipelineCleanup.TrimEvents);
        services.AddJob<NoPayload, TrimDeadHandler>(PipelineCleanup.TrimDead);
        services.AddSchedule(PipelineCleanup.TrimEvents.Kind, PipelineCleanup.TrimEventsCron, PipelineCleanup.TrimEvents, NoPayload.Value);
        services.AddSchedule(PipelineCleanup.TrimDead.Kind, PipelineCleanup.TrimDeadCron, PipelineCleanup.TrimDead, NoPayload.Value);
        return services;
    }

    /// <summary>Registers an event consumer. Startup stops when two consumers share a name or a name breaks the grammar.</summary>
    public static IServiceCollection AddEventConsumer<TConsumer>(this IServiceCollection services)
        where TConsumer : class, IEventConsumer
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new EventConsumerRegistration(typeof(TConsumer)));
        services.TryAddScoped<TConsumer>();
        return services;
    }

    /// <summary>Registers a job kind and its handler. Startup stops on a bad or repeated kind or an option out of range.</summary>
    public static IServiceCollection AddJob<TPayload, THandler>(this IServiceCollection services, JobDefinition<TPayload> definition)
        where THandler : class, IJobHandler<TPayload>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(definition);
        services.AddSingleton(JobRegistration.For<TPayload, THandler>(definition));
        services.TryAddScoped<THandler>();
        return services;
    }

    /// <summary>
    /// Declares a schedule in code: it exists after startup with every field as declared, and is removed once no longer
    /// declared. Throws <see cref="ArgumentException"/> for a bad cron line or time zone, which stops startup.
    /// </summary>
    public static IServiceCollection AddSchedule<T>(this IServiceCollection services, string name, string cron, JobDefinition<T> definition, T payload, string timeZone = "UTC")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
        {
            throw new ArgumentException("A schedule name is 1 to 200 characters.", nameof(name));
        }

        services.AddSingleton(new CodeSchedule(name, CronSchedule.Parse(cron, timeZone), definition, JsonSerializer.Serialize(payload, definition.TypeInfo)));
        return services;
    }

    private static bool Between(TimeSpan value, TimeSpan min, TimeSpan max) => value >= min && value <= max;

    private static string Range(string setting, string min, string max) => $"The setting {setting} must be between {min} and {max}.";
}

/// <summary>
/// The one hosted service of the pipeline: starts the relay, the consumers, the job runner and the scheduler, and stops
/// them together. A test host removes it to drive each step by hand.
/// </summary>
internal sealed class PipelineHost(OutboxRelayService relay, EventConsumerService consumers, JobRunnerService jobs, SchedulerService scheduler) : IHostedService
{
    private IHostedService[] Services => [relay, consumers, jobs, scheduler];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var service in Services)
        {
            await service.StartAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(Services.Select(service => service.StopAsync(cancellationToken)));
}
