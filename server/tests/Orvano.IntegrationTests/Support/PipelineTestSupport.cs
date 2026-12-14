using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Scheduling;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Events;

namespace Orvano.IntegrationTests;

/// <summary>The payload of the test job kinds.</summary>
public sealed record ProbeJob(string Label);

/// <summary>The payload of the test events.</summary>
public sealed record ProbeNote(string Note);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ProbeJob))]
[JsonSerializable(typeof(ProbeNote))]
public sealed partial class PipelineProbeJson : JsonSerializerContext;

/// <summary>The test events and job kinds of spec 0008, "Test support".</summary>
internal static class PipelineProbes
{
    /// <summary>An event about a resource, whose noun is <c>table</c>.</summary>
    public static readonly EventDefinition<ProbeNote> RowCreated = new("probe.row.created", "A probe row was created", "Sent by the pipeline tests.", PipelineProbeJson.Default.ProbeNote, resource: "table");

    /// <summary>An event about no resource.</summary>
    public static readonly EventDefinition<ProbeNote> Noted = new("probe.noted", "A probe note", "Sent by the pipeline tests.", PipelineProbeJson.Default.ProbeNote);

    /// <summary>Runs <see cref="PipelineProbe.WorkBehavior"/>, or records the run and returns.</summary>
    public static readonly JobDefinition<ProbeJob> Work = new("probe.work", PipelineProbeJson.Default.ProbeJob);

    /// <summary>Always throws.</summary>
    public static readonly JobDefinition<ProbeJob> Fail = new("probe.fail", PipelineProbeJson.Default.ProbeJob);

    /// <summary>Waits on <see cref="PipelineProbe.Block"/> or for its cancellation; a 1 second timeout.</summary>
    public static readonly JobDefinition<ProbeJob> Slow = new("probe.slow", PipelineProbeJson.Default.ProbeJob, new JobOptions { Timeout = TimeSpan.FromSeconds(1) });

    /// <summary>Waits on <see cref="PipelineProbe.Block"/>; at most one runs at a time in a process.</summary>
    public static readonly JobDefinition<ProbeJob> Capped = new("probe.capped", PipelineProbeJson.Default.ProbeJob, new JobOptions { MaxConcurrency = 1 });

    /// <summary>Waits on <see cref="PipelineProbe.Block"/> or for its cancellation.</summary>
    public static readonly JobDefinition<ProbeJob> Block = new("probe.block", PipelineProbeJson.Default.ProbeJob);

    /// <summary>Waits on <see cref="PipelineProbe.Block"/> and ignores its cancellation; a 1 second timeout.</summary>
    public static readonly JobDefinition<ProbeJob> Stubborn = new("probe.stubborn", PipelineProbeJson.Default.ProbeJob, new JobOptions { Timeout = TimeSpan.FromSeconds(1) });
}

/// <summary>What the test consumers and jobs saw, and how they should behave (one per host).</summary>
public sealed class PipelineProbe
{
    private int _running;
    private int _maxRunning;

    public ConcurrentDictionary<string, ConcurrentQueue<RecordedEvent>> Seen { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);

    /// <summary>Events each consumer counted through <c>EventConsumerContext.AfterCommit</c>: only batches that committed (spec 0084).</summary>
    public ConcurrentDictionary<string, int> CountedAfterCommit { get; } = new(StringComparer.Ordinal);

    /// <summary>When it returns true for a consumer and an event, that consumer's handler throws.</summary>
    public Func<string, RecordedEvent, bool>? FailWhen { get; set; }

    /// <summary>Whether <c>probe_consumer</c> enqueues a <c>probe.work</c> job for each event it handles.</summary>
    public bool EnqueueWork { get; set; }

    public ConcurrentQueue<JobContext<ProbeJob>> Runs { get; } = new();

    public ConcurrentQueue<TenantSnapshot> Contexts { get; } = new();

    public ConcurrentQueue<string> Cancelled { get; } = new();

    /// <summary>Released to let the blocking kinds finish. Replace it to block again.</summary>
    public TaskCompletionSource Block { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Overrides what <c>probe.work</c> does.</summary>
    public Func<JobContext<ProbeJob>, CancellationToken, Task>? WorkBehavior { get; set; }

    public int MaxRunning => Volatile.Read(ref _maxRunning);

    public IReadOnlyList<long> Positions(string consumer) =>
        Seen.TryGetValue(consumer, out var queue) ? [.. queue.Select(e => e.Position)] : [];

    internal void Record(string consumer, IReadOnlyList<RecordedEvent> events)
    {
        var queue = Seen.GetOrAdd(consumer, _ => new ConcurrentQueue<RecordedEvent>());
        foreach (var e in events)
        {
            queue.Enqueue(e);
        }
    }

    internal IDisposable Enter()
    {
        var now = Interlocked.Increment(ref _running);
        int max;
        do
        {
            max = Volatile.Read(ref _maxRunning);
        }
        while (now > max && Interlocked.CompareExchange(ref _maxRunning, now, max) != max);

        return new Leave(this);
    }

    private sealed class Leave(PipelineProbe probe) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref probe._running);
    }
}

/// <summary>The tenant context a job handler saw.</summary>
public sealed record TenantSnapshot(ActorType ActorType, Guid? OrganizationId, Guid? ProjectId);

internal abstract class ProbeConsumerBase(PipelineProbe probe, IJobQueue queue) : IEventConsumer
{
    public abstract string Name { get; }

    public virtual IReadOnlyCollection<EventDefinition>? Types => null;

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        probe.Calls.AddOrUpdate(Name, 1, (_, n) => n + 1);
        context.AfterCommit(() => probe.CountedAfterCommit.AddOrUpdate(Name, events.Count, (_, n) => n + events.Count));
        if (Name == ProbeConsumer.ConsumerName && probe.EnqueueWork)
        {
            foreach (var e in events)
            {
                await queue.EnqueueAsync(context.Connection, context.Transaction, PipelineProbes.Work, new ProbeJob(e.Event.Type), null, cancellationToken);
            }
        }

        if (events.FirstOrDefault(e => probe.FailWhen?.Invoke(Name, e) == true) is { } failing)
        {
            throw new InvalidOperationException($"The probe consumer fails at position {failing.Position}.");
        }

        probe.Record(Name, events);
    }
}

internal sealed class ProbeConsumer(PipelineProbe probe, IJobQueue queue) : ProbeConsumerBase(probe, queue)
{
    public const string ConsumerName = "probe_consumer";

    public override string Name => ConsumerName;
}

internal sealed class ProbeSecondConsumer(PipelineProbe probe, IJobQueue queue) : ProbeConsumerBase(probe, queue)
{
    public override string Name => "probe_second";
}

internal sealed class ProbeThirdConsumer(PipelineProbe probe, IJobQueue queue) : ProbeConsumerBase(probe, queue)
{
    public override string Name => "probe_third";
}

internal sealed class ProbeFilteredConsumer(PipelineProbe probe, IJobQueue queue) : ProbeConsumerBase(probe, queue)
{
    public override string Name => "probe_filtered";

    public override IReadOnlyCollection<EventDefinition>? Types => [PipelineProbes.Noted];
}

internal sealed class ProbeWorkHandler(PipelineProbe probe, Orvano.Contracts.ITenantContext tenant) : IJobHandler<ProbeJob>
{
    public async Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
    {
        probe.Contexts.Enqueue(new TenantSnapshot(tenant.Actor.Type, tenant.OrganizationId?.Value, tenant.ProjectId?.Value));
        if (probe.WorkBehavior is { } behavior)
        {
            await behavior(job, cancellationToken);
        }

        probe.Runs.Enqueue(job);
    }
}

internal sealed class ProbeFailHandler(PipelineProbe probe) : IJobHandler<ProbeJob>
{
    public Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
    {
        probe.Runs.Enqueue(job);
        throw new InvalidOperationException("The probe job fails on purpose.");
    }
}

/// <summary>The blocking kinds: wait for the block or the cancellation, and record a cancellation.</summary>
internal sealed class ProbeBlockHandler(PipelineProbe probe) : IJobHandler<ProbeJob>
{
    public async Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
    {
        using var running = probe.Enter();
        probe.Runs.Enqueue(job);
        try
        {
            await probe.Block.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            probe.Cancelled.Enqueue(job.Payload.Label);
            throw;
        }
    }
}

/// <summary>A handler that ignores its cancellation.</summary>
internal sealed class ProbeStubbornHandler(PipelineProbe probe) : IJobHandler<ProbeJob>
{
    public async Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
    {
        probe.Runs.Enqueue(job);
        await probe.Block.Task;
    }
}

/// <summary>Jitter fixed to 1, so retry waits are exact.</summary>
internal sealed class FixedJitter : JobJitter
{
    public override double Next() => 1;
}

/// <summary>Signals whose pulses do nothing and are recorded, so only polls wake the loops.</summary>
public sealed class RecordingSignals : IPipelineSignals
{
    public ConcurrentQueue<PipelineSignal> Pulses { get; } = new();

    public long Generation(PipelineSignal signal) => 0;

    public void Pulse(PipelineSignal signal) => Pulses.Enqueue(signal);

    public async Task<long> WaitAsync(PipelineSignal signal, long seenGeneration, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await Task.Delay(timeout, cancellationToken);
        return 0;
    }
}

/// <summary>Builds hosts with the test consumers and kinds, and reaches the pipeline's single steps.</summary>
internal static class PipelineTestHost
{
    public static OrvanoAppFactory Create(
        string connectionString,
        bool withPipeline = false,
        IReadOnlyDictionary<string, string>? settings = null,
        TimeProvider? clock = null,
        IPipelineSignals? signals = null,
        bool consumers = true,
        Action<IServiceCollection>? configure = null) =>
        ApiTestHost.Create(connectionString, settings, services =>
        {
            services.AddSingleton<PipelineProbe>();
            services.AddEvents(PipelineProbes.RowCreated, PipelineProbes.Noted);
            if (consumers)
            {
                services.AddEventConsumer<ProbeConsumer>();
                services.AddEventConsumer<ProbeSecondConsumer>();
                services.AddEventConsumer<ProbeThirdConsumer>();
                services.AddEventConsumer<ProbeFilteredConsumer>();
            }

            services.AddJob<ProbeJob, ProbeWorkHandler>(PipelineProbes.Work);
            services.AddJob<ProbeJob, ProbeFailHandler>(PipelineProbes.Fail);
            services.AddJob<ProbeJob, ProbeBlockHandler>(PipelineProbes.Slow);
            services.AddJob<ProbeJob, ProbeBlockHandler>(PipelineProbes.Capped);
            services.AddJob<ProbeJob, ProbeBlockHandler>(PipelineProbes.Block);
            services.AddJob<ProbeJob, ProbeStubbornHandler>(PipelineProbes.Stubborn);
            services.Replace(ServiceDescriptor.Singleton<JobJitter, FixedJitter>());
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(clock));
            }

            if (signals is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(signals));
            }

            configure?.Invoke(services);
        }, withPipeline: withPipeline);

    public static PipelineProbe Probe(this OrvanoAppFactory factory) => factory.Services.GetRequiredService<PipelineProbe>();

    public static OutboxRelayService Relay(this OrvanoAppFactory factory) => factory.Services.GetRequiredService<OutboxRelayService>();

    public static EventConsumerService Consumers(this OrvanoAppFactory factory) => factory.Services.GetRequiredService<EventConsumerService>();

    public static JobRunnerService Jobs(this OrvanoAppFactory factory) => factory.Services.GetRequiredService<JobRunnerService>();

    public static SchedulerService Scheduler(this OrvanoAppFactory factory) => factory.Services.GetRequiredService<SchedulerService>();

    /// <summary>Writes events in one raw transaction committed through <see cref="ChangeCommitter"/>, as <paramref name="actor"/>.</summary>
    public static async Task WriteEventsAsync(this OrvanoAppFactory factory, Actor actor, CancellationToken cancellationToken, params (EventDefinition<ProbeNote> Definition, string? Resource, string Note)[] events)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(actor);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var (definition, resource, note) in events)
        {
            await outbox.WriteAsync(connection, transaction, definition, null, null, resource, new ProbeNote(note), DateTimeOffset.UtcNow, cancellationToken);
        }

        await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, cancellationToken);
    }

    /// <summary>Writes <c>probe.noted</c> events with these notes, as the system.</summary>
    public static Task WriteNotesAsync(this OrvanoAppFactory factory, CancellationToken cancellationToken, params string[] notes) =>
        factory.WriteEventsAsync(Actor.System, cancellationToken, [.. notes.Select(n => (PipelineProbes.Noted, (string?)null, n))]);

    /// <summary>Enqueues one test job in its own transaction and returns its ID as a UUID, or null for a dedupe hit.</summary>
    public static Task<Guid?> EnqueueAsync(this OrvanoAppFactory factory, JobDefinition<ProbeJob> definition, string label, CancellationToken cancellationToken, EnqueueOptions? options = null) =>
        factory.EnqueueJobAsync(definition, new ProbeJob(label), cancellationToken, options);

    /// <summary>Enqueues one job of any registered kind in its own transaction.</summary>
    public static async Task<Guid?> EnqueueJobAsync<T>(this OrvanoAppFactory factory, JobDefinition<T> definition, T payload, CancellationToken cancellationToken, EnqueueOptions? options = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(connection, transaction, definition, payload, options, cancellationToken);
        await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, cancellationToken);
        return id?.Value;
    }

    /// <summary>Polls until the condition holds, or fails after the timeout.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                Assert.Fail($"Timed out after {timeout.TotalSeconds} seconds waiting for {what}.");
            }

            await Task.Delay(25);
        }
    }

    public static Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what) =>
        WaitUntilAsync(() => Task.FromResult(condition()), timeout, what);
}
