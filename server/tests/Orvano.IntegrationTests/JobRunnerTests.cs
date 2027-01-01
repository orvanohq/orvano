using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The job runner (spec 0008): retries, the two exceptions and the timeout (AC-9); leases, the heartbeat and the lock
/// token (AC-10); and the caps per process and per kind, with two runners on one database (AC-12).
/// </summary>
public sealed class JobRunnerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string JobState = "SELECT state || '|' || attempts || '|' || coalesce(extract(epoch FROM run_at - $1)::int::text, '') || '|' || coalesce(last_error, '') || '|' || (dead_at IS NOT NULL) FROM core.jobs";

    private const string FailError = "System.InvalidOperationException: The probe job fails on purpose.";

    private static readonly int[] DefaultWaits = [5, 20, 80, 320, 900, 900, 900];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_failing_job_waits_5_20_80_320_and_900_seconds_and_is_dead_after_its_eighth_try()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        await factory.EnqueueAsync(PipelineProbes.Fail, "label-must-not-be-logged", Cancel);

        foreach (var (attempt, wait) in DefaultWaits.Select((w, i) => (i + 1, w)))
        {
            await factory.Jobs().RunJobsOnceAsync(Cancel);
            Assert.Equal($"queued|{attempt}|{wait}|{FailError}|false", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));

            clock.Advance(TimeSpan.FromSeconds(wait - 1));
            await factory.Jobs().RunJobsOnceAsync(Cancel);
            Assert.Equal(attempt, factory.Probe().Runs.Count);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal($"dead|8|0|{FailError}|true", await ScalarAsync<string>(owner, JobState.Replace("$1", "run_at", StringComparison.Ordinal), Cancel));
        Assert.Equal(8, factory.Probe().Runs.Count);

        var dead = Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("is dead", StringComparison.Ordinal));
        Assert.Contains("probe.fail", dead.Message, StringComparison.Ordinal);
        Assert.Contains("job_", dead.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("label-must-not-be-logged", factory.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_permanent_failure_or_an_unreadable_payload_is_dead_at_once_and_a_retry_exception_sets_the_wait()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();

        probe.WorkBehavior = (_, _) => throw new PermanentJobException("never again");
        await factory.EnqueueAsync(PipelineProbes.Work, "permanent", Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal("dead|1|0|Orvano.Infrastructure.Jobs.PermanentJobException: never again|true", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));
        await ExecuteAsync(owner, "DELETE FROM core.jobs", Cancel);

        await ExecuteAsync(owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'probe.work', '{\"label\": 5}', 'queued', $1, 0, $1)", Cancel, clock.GetUtcNow());
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.StartsWith("dead|1|0|Orvano.Infrastructure.Jobs.JobPayloadException: The payload of a probe.work job could not be read.", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()), StringComparison.Ordinal);
        await ExecuteAsync(owner, "DELETE FROM core.jobs", Cancel);

        probe.WorkBehavior = (_, _) => throw new JobRetryException(TimeSpan.FromSeconds(30));
        await factory.EnqueueAsync(PipelineProbes.Work, "retry", Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.StartsWith("queued|1|30|Orvano.Infrastructure.Jobs.JobRetryException", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()), StringComparison.Ordinal);

        // On the last try it is dead all the same.
        await ExecuteAsync(owner, "UPDATE core.jobs SET attempts = 7, run_at = $1", Cancel, clock.GetUtcNow());
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.StartsWith("dead|8|", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()), StringComparison.Ordinal);
    }

    private static readonly JobDefinition<ProbeJob> Garbled = new("probe.garbled", PipelineProbeJson.Default.ProbeJob);

    // covers: AC-9: the end of a try is written whatever text its exception carries.
    [Fact]
    public async Task An_error_with_text_postgres_cannot_hold_still_ends_its_try()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock,
            configure: services => services.AddJob<ProbeJob, GarbledHandler>(Garbled)).StartAsync(Cancel);

        await factory.EnqueueAsync(Garbled, "garbled", Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal("queued|1", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts FROM core.jobs", Cancel));
        Assert.Equal(GarbledPrefix + "a\uFFFDb\uFFFDc" + new string('x', 1994 - GarbledPrefix.Length), await ScalarAsync<string>(owner, "SELECT last_error FROM core.jobs", Cancel));
    }

    private const string GarbledPrefix = "System.InvalidOperationException: ";

    /// <summary>Throws text with a NUL, half a character in its middle, and a whole one across the cut at 2,000.</summary>
    private sealed class GarbledHandler : IJobHandler<ProbeJob>
    {
        public Task HandleAsync(JobContext<ProbeJob> job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("a\0b\uD83Dc" + new string('x', 1994 - GarbledPrefix.Length) + "\U0001F600 and more");
    }

    [Fact]
    public async Task A_try_past_its_timeout_is_cancelled_and_counted_and_an_ignored_cancellation_still_frees_its_slot()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Slow, "slow", Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["slow"], probe.Cancelled);
        Assert.Equal("queued|1|5|The job ran longer than its timeout of 00:00:01.|false", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));
        await ExecuteAsync(owner, "DELETE FROM core.jobs", Cancel);

        await factory.EnqueueAsync(PipelineProbes.Stubborn, "stubborn", Cancel);
        var started = TimeProvider.System.GetTimestamp();
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.InRange(TimeProvider.System.GetElapsedTime(started), TimeSpan.FromSeconds(5.5), TimeSpan.FromSeconds(15));
        Assert.Equal(0, factory.Jobs().RunningCount);
        Assert.Equal("queued|1|5|The job ran longer than its timeout of 00:00:01.|false", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));
        Assert.Contains(factory.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("ignored its cancellation", StringComparison.Ordinal));
        probe.Block.TrySetResult();
    }

    [Fact]
    public async Task A_job_whose_worker_died_runs_again_with_its_try_counted_and_dies_after_its_last()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        const string Insert = """
            INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, locked_by, lock_token, locked_until, created_at)
            VALUES (gen_random_uuid(), $2, '{"label": "crashed"}', 'running', $1, $3, gen_random_uuid(), gen_random_uuid(), $1 - interval '1 second', $1)
            """;

        await ExecuteAsync(owner, Insert, Cancel, clock.GetUtcNow(), "probe.work", 1);
        Assert.Equal(1, await factory.Jobs().ReapOnceAsync(Cancel));
        Assert.Equal($"queued|1|5|{JobRunnerService.WorkerStoppedError}|false", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(5));
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, Assert.Single(factory.Probe().Runs).Attempt);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));

        await ExecuteAsync(owner, Insert, Cancel, clock.GetUtcNow(), "probe.work", 8);
        await factory.Jobs().ReapOnceAsync(Cancel);
        Assert.Equal($"dead|8|0|{JobRunnerService.WorkerStoppedError}|true", await ScalarAsync<string>(owner, JobState.Replace("$1", "run_at", StringComparison.Ordinal), Cancel));
        await ExecuteAsync(owner, "DELETE FROM core.jobs", Cancel);

        // A kind nobody here knows goes back at once, with its tries as they were.
        await ExecuteAsync(owner, Insert, Cancel, clock.GetUtcNow(), "nobody.knows", 3);
        await factory.Jobs().ReapOnceAsync(Cancel);
        Assert.Equal($"queued|3|0|{JobRunnerService.WorkerStoppedError}|false", await ScalarAsync<string>(owner, JobState, Cancel, clock.GetUtcNow()));
    }

    [Fact]
    public async Task The_heartbeat_keeps_a_long_job_from_being_reclaimed_and_an_old_token_changes_nothing()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Block, "long", Cancel);
        var runs = await factory.Jobs().StartJobsOnceAsync(Cancel);
        await PipelineTestHost.WaitUntilAsync(() => !probe.Runs.IsEmpty, TimeSpan.FromSeconds(5), "the job to start");
        clock.Advance(TimeSpan.FromSeconds(50));
        await factory.Jobs().HeartbeatOnceAsync(Cancel);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(0, await factory.Jobs().ReapOnceAsync(Cancel));
        Assert.Equal("running", await ScalarAsync<string>(owner, "SELECT state FROM core.jobs", Cancel));

        // Someone else took the job over: this run's finish changes nothing.
        await ExecuteAsync(owner, "UPDATE core.jobs SET lock_token = gen_random_uuid()", Cancel);
        probe.Block.TrySetResult();
        await Task.WhenAll(runs);
        Assert.Equal("running", await ScalarAsync<string>(owner, "SELECT state FROM core.jobs", Cancel));
        Assert.Contains(factory.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("lost its lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_whose_token_is_no_longer_current_is_cancelled_even_when_this_process_claimed_the_job_again()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Block, "first", Cancel);
        var first = await factory.Jobs().StartJobsOnceAsync(Cancel);
        await PipelineTestHost.WaitUntilAsync(() => probe.Runs.Count == 1, TimeSpan.FromSeconds(5), "the first run");

        await ExecuteAsync(owner, "UPDATE core.jobs SET locked_until = $1 - interval '1 second'", Cancel, clock.GetUtcNow());
        await factory.Jobs().ReapOnceAsync(Cancel);
        clock.Advance(TimeSpan.FromSeconds(5));
        var second = await factory.Jobs().StartJobsOnceAsync(Cancel);
        await PipelineTestHost.WaitUntilAsync(() => probe.Runs.Count == 2, TimeSpan.FromSeconds(5), "the second run");

        await factory.Jobs().HeartbeatOnceAsync(Cancel);
        await Task.WhenAll(first);
        Assert.Equal(["first"], probe.Cancelled);
        Assert.Equal("running|2", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts FROM core.jobs", Cancel));

        probe.Block.TrySetResult();
        await Task.WhenAll(second);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
    }

    [Fact]
    public async Task One_process_never_runs_more_than_its_concurrency_or_a_kinds_cap()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, settings: new Dictionary<string, string> { ["Jobs:Concurrency"] = "4" }).StartAsync(Cancel);
        var probe = factory.Probe();
        for (var i = 0; i < 20; i++)
        {
            await factory.EnqueueAsync(PipelineProbes.Block, $"b{i}", Cancel);
        }

        for (var i = 0; i < 3; i++)
        {
            await factory.EnqueueAsync(PipelineProbes.Capped, $"c{i}", Cancel);
        }

        var started = (await factory.Jobs().StartJobsOnceAsync(Cancel)).ToList();
        started.AddRange(await factory.Jobs().StartJobsOnceAsync(Cancel));
        Assert.Equal(4, started.Count);
        Assert.Equal(4L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'running'", Cancel));
        Assert.True(await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'running' AND kind = 'probe.capped'", Cancel) <= 1);
        probe.Block.TrySetResult();
        await Task.WhenAll(started);

        // Drain the rest: never more than 4 at once, never two capped jobs together.
        while (await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel) > 0)
        {
            await factory.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.InRange(probe.MaxRunning, 1, 4);
        Assert.Equal(23, probe.Runs.Count);
    }

    [Fact]
    public async Task A_kind_with_no_cap_takes_every_free_slot_while_others_of_it_run()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, settings: new Dictionary<string, string> { ["Jobs:Concurrency"] = "8" }).StartAsync(Cancel);
        for (var i = 0; i < 4; i++)
        {
            await factory.EnqueueAsync(PipelineProbes.Block, $"first {i}", Cancel);
        }

        var started = (await factory.Jobs().StartJobsOnceAsync(Cancel)).ToList();
        Assert.Equal(4, started.Count);
        for (var i = 0; i < 6; i++)
        {
            await factory.EnqueueAsync(PipelineProbes.Block, $"second {i}", Cancel);
        }

        var more = await factory.Jobs().StartJobsOnceAsync(Cancel);

        Assert.Equal(4, more.Count);
        Assert.Equal(8L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'running'", Cancel));
        factory.Probe().Block.TrySetResult();
        await Task.WhenAll([.. started, .. more]);
    }

    [Fact]
    public async Task A_kind_capped_at_one_runs_one_at_a_time()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        for (var i = 0; i < 3; i++)
        {
            await factory.EnqueueAsync(PipelineProbes.Capped, $"c{i}", Cancel);
        }

        var started = (await factory.Jobs().StartJobsOnceAsync(Cancel)).ToList();
        started.AddRange(await factory.Jobs().StartJobsOnceAsync(Cancel));
        _ = Assert.Single(started);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'running'", Cancel));
        factory.Probe().Block.TrySetResult();
        await Task.WhenAll(started);
    }

    [Fact]
    public async Task Two_runners_on_one_database_claim_disjoint_jobs()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var four = new Dictionary<string, string> { ["Jobs:Concurrency"] = "4" };
        await using var one = await PipelineTestHost.Create(owner, settings: four).StartAsync(Cancel);
        await using var two = await PipelineTestHost.Create(owner, settings: four).StartAsync(Cancel);
        for (var i = 0; i < 6; i++)
        {
            await one.EnqueueAsync(PipelineProbes.Block, $"j{i}", Cancel);
        }

        var claims = await Task.WhenAll(one.Jobs().StartJobsOnceAsync(Cancel), two.Jobs().StartJobsOnceAsync(Cancel));
        await PipelineTestHost.WaitUntilAsync(() => one.Probe().Runs.Count + two.Probe().Runs.Count == 6, TimeSpan.FromSeconds(10), "all six runs");

        var ids = one.Probe().Runs.Concat(two.Probe().Runs).Select(r => r.Id).ToList();
        Assert.Equal(6, ids.Distinct().Count());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(DISTINCT locked_by) FROM core.jobs WHERE state = 'running'", Cancel));

        one.Probe().Block.TrySetResult();
        two.Probe().Block.TrySetResult();
        await Task.WhenAll(claims.SelectMany(c => c));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
    }
}
