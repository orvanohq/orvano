using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// A stop loses nothing (spec 0008, AC-11): a clean stop gives running jobs their grace and puts the rest back without
/// losing a try, and a new host on the same database finishes every event and job the old one left.
/// </summary>
public sealed class PipelineRestartTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_clean_stop_puts_a_cancelled_job_back_without_losing_a_try()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var settings = new Dictionary<string, string> { ["Jobs:ShutdownGrace"] = "00:00:01" };
        var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: settings).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Block, "held", Cancel);
        await PipelineTestHost.WaitUntilAsync(() => !probe.Runs.IsEmpty, TimeSpan.FromSeconds(10), "the job to start");
        Assert.Equal("running|1", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts FROM core.jobs", Cancel));

        await factory.DisposeAsync();

        Assert.Equal(["held"], probe.Cancelled);
        Assert.Equal("queued|0|true", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts || '|' || (lock_token IS NULL AND locked_by IS NULL AND locked_until IS NULL) FROM core.jobs", Cancel));
    }

    [Fact]
    public async Task A_job_that_finishes_inside_the_grace_keeps_its_outcome()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var settings = new Dictionary<string, string> { ["Jobs:ShutdownGrace"] = "00:00:05" };
        var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: settings).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Block, "finishing", Cancel);
        await PipelineTestHost.WaitUntilAsync(() => !probe.Runs.IsEmpty, TimeSpan.FromSeconds(10), "the job to start");

        var stop = factory.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancel);
        probe.Block.TrySetResult();
        await stop;

        Assert.Empty(probe.Cancelled);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
    }

    private static readonly JobDefinition<ProbeJob> Late = new("probe.late", PipelineProbeJson.Default.ProbeJob);

    private static readonly JobDefinition<ProbeJob> Deaf = new("probe.deaf", PipelineProbeJson.Default.ProbeJob);

    [Fact]
    public async Task A_job_that_ends_well_right_after_its_cancellation_is_done_and_not_put_back()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var settings = new Dictionary<string, string> { ["Jobs:ShutdownGrace"] = "00:00:00" };
        var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: settings,
            configure: services => services.AddJob<ProbeJob, LateHandler>(Late)).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(Late, "late", Cancel);
        await PipelineTestHost.WaitUntilAsync(() => !probe.Runs.IsEmpty, TimeSpan.FromSeconds(10), "the job to start");
        await factory.DisposeAsync();

        Assert.Equal(["late"], probe.Cancelled);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
    }

    [Fact]
    public async Task A_job_that_ignores_its_cancellation_is_put_back_inside_the_hosts_shutdown_time()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var settings = new Dictionary<string, string> { ["Jobs:ShutdownGrace"] = "00:00:00" };
        var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: settings,
            configure: services => services.AddJob<ProbeJob, DeafHandler>(Deaf)).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(Deaf, "deaf", Cancel);
        await PipelineTestHost.WaitUntilAsync(() => !probe.Runs.IsEmpty, TimeSpan.FromSeconds(10), "the job to start");
        var started = TimeProvider.System.GetTimestamp();
        await factory.DisposeAsync();

        // The host allows the grace (none here) and 10 seconds more.
        Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal("queued|0|true", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts || '|' || (lock_token IS NULL AND locked_by IS NULL AND locked_until IS NULL) FROM core.jobs", Cancel));
        probe.Block.TrySetResult();
    }

    /// <summary>Waits for its cancellation, then still needs two seconds to finish its work, and ends well.</summary>
    private sealed class LateHandler(PipelineProbe probe) : IJobHandler<ProbeJob>
    {
        public async Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
        {
            probe.Runs.Enqueue(job);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                probe.Cancelled.Enqueue(job.Payload.Label);
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
        }
    }

    /// <summary>Never looks at its cancellation.</summary>
    private sealed class DeafHandler(PipelineProbe probe) : IJobHandler<ProbeJob>
    {
        public async Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken)
        {
            probe.Runs.Enqueue(job);
            await probe.Block.Task;
        }
    }

    [Fact]
    public async Task A_new_host_finishes_every_event_and_job_the_stopped_one_left()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var shortLease = new Dictionary<string, string> { ["Jobs:Lease"] = "00:00:10" };
        var consumers = new[] { ProbeConsumer.ConsumerName, "probe_second", "probe_third" };

        // The first host has no worker: its steps leave work at every stage, and one job is running when it goes.
        await using (var first = await PipelineTestHost.Create(owner, settings: shortLease).StartAsync(Cancel))
        {
            foreach (var name in consumers.Append("probe_filtered"))
            {
                await first.Consumers().RunConsumerOnceAsync(name, Cancel);
            }

            await first.WriteNotesAsync(Cancel, "logged-1", "logged-2");
            await first.Relay().RelayOnceAsync(Cancel);
            await first.Consumers().RunConsumerOnceAsync(ProbeConsumer.ConsumerName, Cancel);
            await first.WriteNotesAsync(Cancel, "logged-3");
            await first.Relay().RelayOnceAsync(Cancel);
            await first.WriteNotesAsync(Cancel, "outbox-1", "outbox-2");
            await first.EnqueueAsync(PipelineProbes.Block, "running", Cancel);
            _ = await first.Jobs().StartJobsOnceAsync(Cancel);
            await PipelineTestHost.WaitUntilAsync(() => first.Probe().Runs.Any(r => r.Payload.Label == "running"), TimeSpan.FromSeconds(10), "the running job");
            await first.EnqueueAsync(PipelineProbes.Work, "queued-1", Cancel);
            await first.EnqueueAsync(PipelineProbes.Work, "queued-2", Cancel);
        }

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'running'", Cancel));

        await using var second = await PipelineTestHost.Create(owner, withPipeline: true, settings: shortLease).StartAsync(Cancel);
        var probe = second.Probe();
        probe.Block.TrySetResult();

        await PipelineTestHost.WaitUntilAsync(() => consumers.All(n => probe.Positions(n).Count >= (n == ProbeConsumer.ConsumerName ? 3 : 5)), TimeSpan.FromSeconds(15), "every consumer to catch up");
        await PipelineTestHost.WaitUntilAsync(async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel) == 0, TimeSpan.FromSeconds(40), "every job to run, the running one after its lease");

        Assert.Equal([3L, 4L, 5L], probe.Positions(ProbeConsumer.ConsumerName));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], probe.Positions("probe_second"));
        Assert.Equal(["queued-1", "queued-2", "running"], probe.Runs.Select(r => r.Payload.Label).Order());
        Assert.Equal(2, probe.Runs.Single(r => r.Payload.Label == "running").Attempt);
    }
}
