using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Cleanup (spec 0008, AC-14): the log trim never passes a consumer that has not handled an event and says so loudly,
/// old dead rows go, and a dead job can be retried.
/// </summary>
public sealed class PipelineCleanupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_trim_deletes_old_events_every_consumer_passed_and_logs_the_one_holding_it_back()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        string[] consumers = [ProbeConsumer.ConsumerName, "probe_second", "probe_third", "probe_filtered"];
        foreach (var name in consumers)
        {
            await factory.Consumers().RunConsumerOnceAsync(name, Cancel);
        }

        await factory.WriteNotesAsync(Cancel, "1", "2", "3");
        await factory.Relay().RelayOnceAsync(Cancel);
        foreach (var name in consumers.Where(n => n != "probe_third"))
        {
            await factory.Consumers().RunConsumerOnceAsync(name, Cancel);
        }

        clock.Advance(TimeSpan.FromHours(25));
        await factory.WriteNotesAsync(Cancel, "fresh");
        await factory.Relay().RelayOnceAsync(Cancel);

        await TrimAsync(factory);
        Assert.Equal(4L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events", Cancel));
        var behind = Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("probe_third", StringComparison.Ordinal));
        Assert.Contains("4 events behind", behind.Message, StringComparison.Ordinal);

        await factory.Consumers().RunConsumerOnceAsync("probe_third", Cancel);
        await TrimAsync(factory);
        Assert.Equal(["4"], await ColumnAsync(owner, "SELECT position FROM core.events", Cancel));
        Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("behind", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dead_jobs_and_parked_events_older_than_seven_days_go_and_younger_ones_stay()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        foreach (var (label, age) in new[] { ("old", 8), ("young", 6) })
        {
            await ExecuteAsync(owner, """
                INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, last_error, created_at, dead_at)
                VALUES (gen_random_uuid(), 'probe.fail', jsonb_build_object('label', $2::text), 'dead', $1, 8, 'x', $1, $1)
                """, Cancel, clock.GetUtcNow().AddDays(-age), label);
            await ExecuteAsync(owner, """
                INSERT INTO core.dead_events (consumer, event_id, position, type, actor_type, payload, occurred_at, recorded_at, error, attempts, failed_at)
                VALUES ($2, gen_random_uuid(), 1, 'probe.noted', 'system', '{}', $1, $1, 'x', 5, $1)
                """, Cancel, clock.GetUtcNow().AddDays(-age), label);
        }

        await factory.EnqueueJobAsync(PipelineCleanup.TrimDead, NoPayload.Value, Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(["young"], await ColumnAsync(owner, "SELECT payload->>'label' FROM core.jobs", Cancel));
        Assert.Equal(["young"], await ColumnAsync(owner, "SELECT consumer FROM core.dead_events", Cancel));
    }

    [Fact]
    public async Task A_dead_job_retried_while_the_trim_waits_for_it_stays()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        await ExecuteAsync(owner, """
            INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, last_error, created_at, dead_at)
            VALUES (gen_random_uuid(), 'probe.fail', '{}', 'dead', $1, 8, 'x', $1, $1)
            """, Cancel, clock.GetUtcNow().AddDays(-8));

        // The retry's own update, held open until the trim waits for the row.
        await using var retrying = new NpgsqlConnection(owner);
        await retrying.OpenAsync(Cancel);
        await using var transaction = await retrying.BeginTransactionAsync(Cancel);
        await using (var retry = new NpgsqlCommand("UPDATE core.jobs SET state = 'queued', attempts = 0, run_at = $1, dead_at = NULL, last_error = NULL WHERE state = 'dead'", retrying, transaction))
        {
            retry.Parameters.Add(new NpgsqlParameter { Value = clock.GetUtcNow().AddHours(1) });
            Assert.Equal(1, await retry.ExecuteNonQueryAsync(Cancel));
        }

        await factory.EnqueueJobAsync(PipelineCleanup.TrimDead, NoPayload.Value, Cancel);
        var trim = Task.Run(() => factory.Jobs().RunJobsOnceAsync(Cancel), Cancel);
        await LockWaits.UntilBlockedAsync(postgres.SuperuserFor(owner), "DELETE FROM core.jobs WHERE id IN", trim, Cancel);
        await transaction.CommitAsync(Cancel);
        await trim;

        Assert.Equal(["queued"], await ColumnAsync(owner, "SELECT state FROM core.jobs WHERE kind = 'probe.fail'", Cancel));
    }

    [Fact]
    public async Task A_dead_job_can_be_retried_unless_it_is_not_dead_or_its_key_is_taken()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var admin = factory.Services.GetRequiredService<IPipelineAdmin>();

        var dead = (await factory.EnqueueAsync(PipelineProbes.Fail, "x", Cancel, new EnqueueOptions { DedupeKey = "k" }))!.Value;
        await ExecuteAsync(owner, "UPDATE core.jobs SET state = 'dead', attempts = 8, dead_at = $1, last_error = 'boom'", Cancel, clock.GetUtcNow());
        var live = (await factory.EnqueueAsync(PipelineProbes.Work, "y", Cancel, new EnqueueOptions { DedupeKey = "k" }))!.Value;

        Assert.False(await admin.RetryDeadJobAsync(JobId.From(dead), Cancel));
        Assert.False(await admin.RetryDeadJobAsync(JobId.From(live), Cancel));

        await ExecuteAsync(owner, "DELETE FROM core.jobs WHERE id = $1", Cancel, live);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(await admin.RetryDeadJobAsync(JobId.From(dead), Cancel));
        Assert.Equal("queued|0|0|true", await ScalarAsync<string>(owner,
            "SELECT state || '|' || attempts || '|' || extract(epoch FROM run_at - $1)::int || '|' || (dead_at IS NULL AND last_error IS NULL) FROM core.jobs", Cancel, clock.GetUtcNow()));
    }

    private static async Task TrimAsync(OrvanoAppFactory factory)
    {
        await factory.EnqueueJobAsync(PipelineCleanup.TrimEvents, NoPayload.Value, Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);
    }
}
