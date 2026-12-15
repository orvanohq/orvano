using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Scheduling;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The scheduler (spec 0008, AC-13): one job per due time, a skipped run while the last job is live, one run after any
/// downtime, code schedules kept as declared, and a broken or unknown row that never holds up another.
/// </summary>
public sealed class SchedulerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string ProbeJobs = "SELECT count(*) FROM core.jobs WHERE kind = 'probe.work'";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Code_schedules_exist_as_declared_after_startup_and_undeclared_ones_are_removed()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        await ExecuteAsync(owner, """
            INSERT INTO core.schedules (id, name, source, cron, time_zone, job_kind, payload, enabled, next_run_at, created_at, updated_at)
            VALUES (gen_random_uuid(), 'old.schedule', 'code', '* * * * *', 'UTC', 'probe.work', '{}', true, now(), now(), now()),
                   (gen_random_uuid(), 'events.trim', 'code', '0 0 * * *', 'UTC', 'events.trim', '{}', false, NULL, now(), now()),
                   (gen_random_uuid(), 'kept.data', 'data', '* * * * *', 'UTC', 'probe.work', '{}', true, now(), now(), now())
            """, Cancel);

        await factory.Scheduler().SyncCodeSchedulesAsync(Cancel);

        Assert.Equal(
            ["ai.agent_tokens.trim|code|50 3 * * *|UTC|ai.agent_tokens.trim|{}|true|2026-11-30 03:50:00+00",
             "ai.approvals.trim|code|55 3 * * *|UTC|ai.approvals.trim|{}|true|2026-11-30 03:55:00+00",
             "ai.oauth.trim|code|0 4 * * *|UTC|ai.oauth.trim|{}|true|2026-11-30 04:00:00+00",
             "audit.trim|code|23 * * * *|UTC|audit.trim|{}|true|2026-11-29 12:23:00+00",
             "auth.sessions.trim|code|30 3 * * *|UTC|auth.sessions.trim|{}|true|2026-11-30 03:30:00+00",
             "auth.signing_keys.trim|code|7 * * * *|UTC|auth.signing_keys.trim|{}|true|2026-11-29 12:07:00+00",
             "auth.user_sessions.trim|code|40 3 * * *|UTC|auth.user_sessions.trim|{}|true|2026-11-30 03:40:00+00",
             "backups.nightly|code|0 2 * * *|UTC|backups.run|{\"backup_id\": null}|true|2026-11-30 02:00:00+00",
             "backups.trim|code|30 * * * *|UTC|backups.trim|{}|true|2026-11-29 12:30:00+00",
             "db.migrations.trim|code|40 3 * * *|UTC|db.migrations.trim|{}|true|2026-11-30 03:40:00+00",
             "email.messages.trim|code|50 3 * * *|UTC|email.messages.trim|{}|true|2026-11-30 03:50:00+00",
             "events.trim|code|*/10 * * * *|UTC|events.trim|{}|true|2026-11-29 12:10:00+00",
             "functions.builds.trim|code|17 4 * * *|UTC|functions.builds.trim|{}|true|2026-11-30 04:17:00+00",
             "functions.trim_runs|code|*/10 * * * *|UTC|functions.trim_runs|{}|true|2026-11-29 12:10:00+00",
             "github.trim|code|25 3 * * *|UTC|github.trim|{}|true|2026-11-30 03:25:00+00", "kept.data|data",
             "logs.partitions|code|5 * * * *|UTC|logs.partitions|{}|true|2026-11-29 12:05:00+00", "pipeline.trim_dead|code|17 * * * *|UTC|pipeline.trim_dead|{}|true|2026-11-29 12:17:00+00",
             "sites.domains.check|code|*/5 * * * *|UTC|sites.domains.check|{}|true|2026-11-29 12:05:00+00",
             "sites.prune_previews|code|17 5 * * *|UTC|sites.prune_previews|{}|true|2026-11-30 05:17:00+00",
             "sites.sweep|code|47 4 * * *|UTC|sites.sweep|{}|true|2026-11-30 04:47:00+00",
             "storage.sweep|code|20 4 * * *|UTC|storage.sweep|{}|true|2026-11-30 04:20:00+00",
             "storage.uploads.trim|code|*/15 * * * *|UTC|storage.uploads.trim|{}|true|2026-11-29 12:15:00+00",
             "usage.measure|code|*/5 * * * *|UTC|usage.measure|{}|true|2026-11-29 12:05:00+00",
             "usage.trim|code|23 4 * * *|UTC|usage.trim|{}|true|2026-11-30 04:23:00+00",
             "webhooks.dispatch|code|*/5 * * * *|UTC|webhooks.dispatch|{}|true|2026-11-29 12:05:00+00",
             "webhooks.messages.trim|code|25 * * * *|UTC|webhooks.messages.trim|{}|true|2026-11-29 12:25:00+00"],
            await ColumnAsync(owner, """
                SELECT CASE WHEN source = 'code'
                  THEN name || '|' || source || '|' || cron || '|' || time_zone || '|' || job_kind || '|' || payload::text || '|' || enabled || '|' || to_char(next_run_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || '+00'
                  ELSE name || '|' || source END
                FROM core.schedules ORDER BY name
                """, Cancel));

        // A code schedule cannot be changed at runtime.
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IScheduler>().UpsertAsync(
            connection, transaction, new ScheduleRequest<ProbeJob>("events.trim", "* * * * *", PipelineProbes.Work, new ProbeJob("x")), Cancel));
    }

    [Fact]
    public async Task A_schedule_fires_once_per_due_minute_skips_while_its_job_is_live_and_runs_once_after_downtime()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        await UpsertAsync(factory, new ScheduleRequest<ProbeJob>("minutely", "* * * * *", PipelineProbes.Work, new ProbeJob("tick")));
        var scheduler = factory.Scheduler();

        await scheduler.TickSchedulesOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, ProbeJobs, Cancel));

        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickSchedulesOnceAsync(Cancel);
        await scheduler.TickSchedulesOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, ProbeJobs, Cancel));
        Assert.Equal("12:01|12:02", await TimesAsync(owner, "minutely"));

        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickSchedulesOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, ProbeJobs, Cancel));
        Assert.Equal("12:02|12:03", await TimesAsync(owner, "minutely"));
        Assert.Contains(factory.Logs.Entries, e => e.Message.Contains("minutely skipped a run", StringComparison.Ordinal));

        await factory.Jobs().RunJobsOnceAsync(Cancel);
        clock.Advance(TimeSpan.FromHours(2));
        await scheduler.TickSchedulesOnceAsync(Cancel);
        await scheduler.TickSchedulesOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, ProbeJobs, Cancel));
        Assert.Equal("14:02|14:03", await TimesAsync(owner, "minutely"));
        Assert.Equal($"schedule:{await ScalarAsync<string>(owner, "SELECT id::text FROM core.schedules WHERE name = 'minutely'", Cancel)}", await ScalarAsync<string>(owner, "SELECT dedupe_key FROM core.jobs WHERE kind = 'probe.work'", Cancel));
    }

    [Fact]
    public async Task A_time_zone_a_change_and_a_pause_work_out_the_next_run_again()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero));
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);

        await UpsertAsync(factory, new ScheduleRequest<ProbeJob>("morning", "0 9 * * *", PipelineProbes.Work, new ProbeJob("m")) { TimeZone = "Europe/Amsterdam" });
        Assert.Equal("2026-03-29 07:00", await NextAsync(owner, "morning"));

        await UpsertAsync(factory, new ScheduleRequest<ProbeJob>("morning", "0 9 * * *", PipelineProbes.Work, new ProbeJob("m")) { TimeZone = "Europe/Amsterdam", Enabled = false });
        Assert.Null(await NextAsync(owner, "morning"));

        clock.Advance(TimeSpan.FromDays(1));
        await UpsertAsync(factory, new ScheduleRequest<ProbeJob>("morning", "0 9 * * *", PipelineProbes.Work, new ProbeJob("m")) { TimeZone = "UTC" });
        Assert.Equal("2026-03-30 09:00", await NextAsync(owner, "morning"));

        await Assert.ThrowsAsync<ArgumentException>(() => UpsertAsync(factory, new ScheduleRequest<ProbeJob>("bad", "61 * * * *", PipelineProbes.Work, new ProbeJob("x"))));
        await Assert.ThrowsAsync<ArgumentException>(() => UpsertAsync(factory, new ScheduleRequest<ProbeJob>("bad", "* * * * *", PipelineProbes.Work, new ProbeJob("x")) { TimeZone = "Mars/Olympus" }));
    }

    [Fact]
    public async Task Unknown_kinds_and_broken_rows_never_hold_up_a_valid_schedule()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        await ExecuteAsync(owner, """
            INSERT INTO core.schedules (id, name, source, cron, time_zone, job_kind, payload, enabled, next_run_at, created_at, updated_at)
            SELECT gen_random_uuid(), 'unknown-' || n, 'data', '* * * * *', 'UTC', 'nobody.knows', '{}', true, $1 - interval '1 hour', $1, $1
            FROM generate_series(1, 150) n
            """, Cancel, clock.GetUtcNow());
        await ExecuteAsync(owner, """
            INSERT INTO core.schedules (id, name, source, cron, time_zone, job_kind, payload, enabled, next_run_at, created_at, updated_at)
            VALUES (gen_random_uuid(), 'broken', 'data', 'not a cron', 'UTC', 'probe.work', '{}', true, $1 - interval '2 hours', $1, $1),
                   (gen_random_uuid(), 'valid', 'data', '* * * * *', 'UTC', 'probe.work', '{"label": "valid"}', true, $1 - interval '1 minute', $1, $1)
            """, Cancel, clock.GetUtcNow());

        await factory.Scheduler().TickSchedulesOnceAsync(Cancel);
        await factory.Scheduler().TickSchedulesOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, ProbeJobs, Cancel));
        Assert.Null(await NextAsync(owner, "broken"));
        Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("broken", StringComparison.Ordinal));
        Assert.Equal(150L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE job_kind = 'nobody.knows' AND last_run_at IS NULL", Cancel));
    }

    [Fact]
    public async Task With_the_worker_on_a_due_schedule_adds_its_job_within_five_seconds()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true).StartAsync(Cancel);
        var probe = factory.Probe();
        await UpsertAsync(factory, new ScheduleRequest<ProbeJob>("soon", "* * * * *", PipelineProbes.Work, new ProbeJob("soon")));

        var due = DateTimeOffset.UtcNow.AddSeconds(2);
        await ExecuteAsync(owner, "UPDATE core.schedules SET next_run_at = $1 WHERE name = 'soon'", Cancel, due);

        await PipelineTestHost.WaitUntilAsync(() => probe.Runs.Any(r => r.Payload.Label == "soon"), TimeSpan.FromSeconds(10), "the scheduled job to run");
        var added = await ScalarAsync<DateTime>(owner, "SELECT last_run_at FROM core.schedules WHERE name = 'soon'", Cancel);
        Assert.InRange(new DateTimeOffset(added, TimeSpan.Zero) - due, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    private static async Task UpsertAsync<T>(OrvanoAppFactory factory, ScheduleRequest<T> request)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<IScheduler>().UpsertAsync(connection, transaction, request, Cancel);
        await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, Cancel);
    }

    private static Task<string?> TimesAsync(string owner, string name) => ScalarAsync<string>(owner,
        "SELECT to_char(last_run_at AT TIME ZONE 'UTC', 'HH24:MI') || '|' || to_char(next_run_at AT TIME ZONE 'UTC', 'HH24:MI') FROM core.schedules WHERE name = $1", Cancel, name);

    private static Task<string?> NextAsync(string owner, string name) => ScalarAsync<string>(owner,
        "SELECT to_char(next_run_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI') FROM core.schedules WHERE name = $1", Cancel, name);
}
