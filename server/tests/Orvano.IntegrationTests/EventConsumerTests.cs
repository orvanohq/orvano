using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Consumers (spec 0008): the handler's work commits with the bookmark and a new consumer starts at the head (AC-4); one
/// failing consumer delays no other (AC-5); a failed batch goes one at a time and a poison event is parked and can be
/// replayed (AC-6); and the signals wake every consumer through each commit point, with the poll as the safety net (AC-7).
/// </summary>
public sealed class EventConsumerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string First = ProbeConsumer.ConsumerName;
    private const string Second = "probe_second";
    private const string Third = "probe_third";
    private static readonly TimeSpan Wakeup = TimeSpan.FromSeconds(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_handler_that_throws_keeps_none_of_its_work_and_gets_the_same_events_again()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        var probe = factory.Probe();
        probe.EnqueueWork = true;
        await factory.Consumers().RunConsumerOnceAsync(First, Cancel);

        await factory.WriteNotesAsync(Cancel, "one", "two");
        await factory.Relay().RelayOnceAsync(Cancel);

        probe.FailWhen = (name, _) => name == First;
        Assert.Equal(ConsumerRound.Failed, await factory.Consumers().RunConsumerOnceAsync(First, Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
        Assert.Equal("0|2|0", await ScalarAsync<string>(owner, "SELECT position || '|' || single_until || '|' || attempts FROM core.event_cursors WHERE consumer = $1", Cancel, First));
        Assert.False(probe.CountedAfterCommit.ContainsKey(First));

        probe.FailWhen = null;
        Assert.Equal(ConsumerRound.Handled, await factory.Consumers().RunConsumerOnceAsync(First, Cancel));
        Assert.Equal(ConsumerRound.Handled, await factory.Consumers().RunConsumerOnceAsync(First, Cancel));
        Assert.Equal(ConsumerRound.Idle, await factory.Consumers().RunConsumerOnceAsync(First, Cancel));

        Assert.Equal([1L, 2L], probe.Positions(First));
        // An after commit action runs once per committed batch, never for the batch that rolled back (spec 0084, AC-2).
        Assert.Equal(2, probe.CountedAfterCommit[First]);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));
        Assert.Equal("2|", await ScalarAsync<string>(owner, "SELECT position || '|' || coalesce(single_until::text, '') FROM core.event_cursors WHERE consumer = $1", Cancel, First));
    }

    [Fact]
    public async Task A_new_consumer_starts_at_the_head_and_a_filtered_one_gets_only_its_types()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        var probe = factory.Probe();
        await factory.Consumers().RunConsumerOnceAsync("probe_filtered", Cancel);

        await factory.WriteNotesAsync(Cancel, "before");
        await factory.Relay().RelayOnceAsync(Cancel);

        Assert.Equal(ConsumerRound.Idle, await factory.Consumers().RunConsumerOnceAsync(Second, Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT position FROM core.event_cursors WHERE consumer = $1", Cancel, Second));

        await factory.WriteEventsAsync(Actor.System, Cancel, (PipelineProbes.RowCreated, "posts", "row"), (PipelineProbes.Noted, null, "after"));
        await factory.Relay().RelayOnceAsync(Cancel);
        await factory.Consumers().RunConsumerOnceAsync(Second, Cancel);
        await factory.Consumers().RunConsumerOnceAsync("probe_filtered", Cancel);

        Assert.Equal([2L, 3L], probe.Positions(Second));
        Assert.Equal([1L, 3L], probe.Positions("probe_filtered"));
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT position FROM core.event_cursors WHERE consumer = 'probe_filtered'", Cancel));
    }

    [Fact]
    public async Task A_bookmark_behind_the_trimmed_log_jumps_to_the_oldest_kept_event_and_says_so()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        await ExecuteAsync(owner, "INSERT INTO core.event_cursors (consumer, position, updated_at) VALUES ('probe_third', 0, now())", Cancel);

        await factory.WriteNotesAsync(Cancel, [.. Enumerable.Range(1, 12).Select(i => $"n{i}")]);
        await factory.Relay().RelayOnceAsync(Cancel);
        await ExecuteAsync(owner, "DELETE FROM core.events WHERE position < 10", Cancel);

        await factory.Consumers().EnsureCursorAsync(Third, Cancel);

        Assert.Equal(9L, await ScalarAsync<long>(owner, "SELECT position FROM core.event_cursors WHERE consumer = $1", Cancel, Third));
        Assert.Contains(factory.Logs.Entries, e => e.Message.Contains("probe_third", StringComparison.Ordinal) && e.Message.Contains("skipped 9 events", StringComparison.Ordinal));
        await factory.Consumers().RunConsumerOnceAsync(Third, Cancel);
        Assert.Equal([10L, 11L, 12L], factory.Probe().Positions(Third));
    }

    [Fact]
    public async Task A_consumer_that_always_fails_delays_no_other_consumer()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true).StartAsync(Cancel);
        var probe = factory.Probe();
        probe.FailWhen = (name, _) => name == Second;
        await WaitForBookmarksAsync(owner);

        await factory.WriteNotesAsync(Cancel, "a", "b", "c", "d", "e");

        // The wait covers every condition asserted below: the healthy consumers may finish before the pipeline first tries Second.
        await PipelineTestHost.WaitUntilAsync(
            () => probe.Positions(First).Count == 5 && probe.Positions(Third).Count == 5 && probe.Calls.GetValueOrDefault(Second) > 0,
            Wakeup * 2,
            "the healthy consumers to see every event and the failing one to be tried");
        Assert.Empty(probe.Positions(Second));
    }

    [Fact]
    public async Task A_poison_event_is_parked_after_its_last_try_and_the_consumer_moves_on()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();
        var consumers = factory.Consumers();
        await consumers.RunConsumerOnceAsync(Second, Cancel);

        await factory.WriteNotesAsync(Cancel, "1", "2", "3", "4", "5");
        await factory.Relay().RelayOnceAsync(Cancel);
        probe.FailWhen = (name, e) => name == Second && e.Position == 3;

        Assert.Equal(ConsumerRound.Failed, await consumers.RunConsumerOnceAsync(Second, Cancel));   // the batch
        Assert.Equal(ConsumerRound.Handled, await consumers.RunConsumerOnceAsync(Second, Cancel));  // 1
        Assert.Equal(ConsumerRound.Handled, await consumers.RunConsumerOnceAsync(Second, Cancel));  // 2
        foreach (var wait in new[] { 1, 5, 25, 125 })
        {
            Assert.Equal(ConsumerRound.Failed, await consumers.RunConsumerOnceAsync(Second, Cancel));
            clock.Advance(TimeSpan.FromSeconds(wait - 0.5));
            Assert.Equal(ConsumerRound.Waiting, await consumers.RunConsumerOnceAsync(Second, Cancel));
            clock.Advance(TimeSpan.FromSeconds(0.5));
        }

        Assert.Equal(ConsumerRound.Failed, await consumers.RunConsumerOnceAsync(Second, Cancel));   // the fifth try parks it
        Assert.Equal(ConsumerRound.Handled, await consumers.RunConsumerOnceAsync(Second, Cancel));  // 4
        Assert.Equal(ConsumerRound.Handled, await consumers.RunConsumerOnceAsync(Second, Cancel));  // 5
        Assert.Equal(ConsumerRound.Idle, await consumers.RunConsumerOnceAsync(Second, Cancel));

        Assert.Equal([1L, 2L, 4L, 5L], probe.Positions(Second));
        var parked = await ColumnAsync(owner, "SELECT position || '|' || attempts || '|' || (payload->>'note') || '|' || error FROM core.dead_events WHERE consumer = $1", Cancel, Second);
        Assert.Equal("3|5|3|System.InvalidOperationException: The probe consumer fails at position 3.", Assert.Single(parked));
        var error = Assert.Single(factory.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains("parked", StringComparison.Ordinal));
        Assert.Contains("probe_second", error.Message, StringComparison.Ordinal);

        // Replay: a failing handler lets the error through and keeps the row; a fixed one removes it.
        var eventId = EventId.From(Guid.Parse(await ScalarAsync<string>(owner, "SELECT event_id::text FROM core.dead_events", Cancel) ?? ""));
        var admin = factory.Services.GetRequiredService<IPipelineAdmin>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.ReplayDeadEventAsync(Second, eventId, Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.dead_events", Cancel));

        probe.FailWhen = null;
        Assert.True(await admin.ReplayDeadEventAsync(Second, eventId, Cancel));
        Assert.False(await admin.ReplayDeadEventAsync(Second, eventId, Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.dead_events", Cancel));
        Assert.Equal([1L, 2L, 4L, 5L, 3L], probe.Positions(Second));
    }

    [Fact]
    public async Task The_signal_wakes_every_consumer_within_two_seconds_through_each_commit_point()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var minute = new Dictionary<string, string> { ["Events:PollInterval"] = "00:01:00", ["Jobs:PollInterval"] = "00:01:00", ["Scheduler:PollInterval"] = "00:01:00" };
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: minute).StartAsync(Cancel);
        var appUser = factory.Services.GetRequiredService<DatabaseLogins>().AppUser;
        await ProbeDatabase.CreateSharedAsync(owner, appUser, Cancel);
        var organization = await SeedOrganizationAsync(owner, Cancel);
        await WaitForBookmarksAsync(owner);

        // The raw commit point (the provisioner commits through ChangeCommitter).
        var project = await CommitAndWaitAsync(factory, () => CreatedProjectAsync(factory.Services, organization, "Wake", Cancel));

        // The tenant transaction.
        await CommitAndWaitAsync(factory, async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System, organization, project);
            await using var tx = await scope.ServiceProvider.GetRequiredService<ITenantDatabase>().BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
            await tx.RunAsPlatformAsync((c, t) => scope.ServiceProvider.GetRequiredService<IOutboxWriter>().WriteAsync(c, t, PipelineProbes.Noted, organization, project, null, new ProbeNote("tenant"), DateTimeOffset.UtcNow, Cancel), Cancel);
            await tx.CommitAsync(Cancel);
            return 0;
        });

        // EF Core.
        await CommitAndWaitAsync(factory, async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var db = scope.ServiceProvider.GetRequiredService<ApiProbeDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(Cancel);
            await scope.ServiceProvider.GetRequiredService<IOutboxWriter>().WriteAsync((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)tx.GetDbTransaction(),
                PipelineProbes.Noted, null, null, null, new ProbeNote("ef"), DateTimeOffset.UtcNow, Cancel);
            db.Probes.Add(new ProbeRow { Id = Guid.CreateVersion7(), Name = "wake" });
            await db.SaveChangesAsync(Cancel);
            await tx.CommitAsync(Cancel);
            return 0;
        });
    }

    [Fact]
    public async Task With_the_signals_silent_the_poll_still_delivers_within_two_seconds()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var fast = new Dictionary<string, string> { ["Events:PollInterval"] = "00:00:00.2" };
        var signals = new RecordingSignals();
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: fast, signals: signals).StartAsync(Cancel);
        await WaitForBookmarksAsync(owner);

        await CommitAndWaitAsync(factory, async () =>
        {
            await factory.WriteNotesAsync(Cancel, "polled");
            return 0;
        });
        Assert.Contains(PipelineSignal.Outbox, signals.Pulses);
    }

    private static async Task<T> CommitAndWaitAsync<T>(OrvanoAppFactory factory, Func<Task<T>> commit)
    {
        var probe = factory.Probe();
        var before = new[] { First, Second, Third }.ToDictionary(n => n, n => probe.Positions(n).Count);
        var result = await commit();
        var started = TimeProvider.System.GetTimestamp();
        await PipelineTestHost.WaitUntilAsync(() => before.All(pair => probe.Positions(pair.Key).Count > pair.Value), Wakeup * 2, "every consumer to see the new event");
        Assert.True(TimeProvider.System.GetElapsedTime(started) < Wakeup, $"The event took {TimeProvider.System.GetElapsedTime(started).TotalMilliseconds} ms to arrive.");
        return result;
    }

    private static async Task WaitForBookmarksAsync(string owner) =>
        await PipelineTestHost.WaitUntilAsync(async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.event_cursors", Cancel) == 26, TimeSpan.FromSeconds(10), "every consumer's bookmark (the probes, projects_setup, projects_members, auth_members, auth_projects, email_projects, email_users, db_projects, ai_issuers, ai_projects, ai_approvals, storage_projects, realtime_projects, functions_projects, function_triggers, webhooks, logs, sites_projects, sites_functions, usage_projects, backups_projects, functions_restore and sites_restore)");
}
