using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Pipeline;
using static Orvano.IntegrationTests.AuditTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Retention (spec 0014, AC-11 to AC-13, AC-23): with no retention the trim does nothing; with one it removes what is
/// older, records each transaction with its own event and audit row, and never removes a row younger than 90 days.
/// </summary>
public sealed class AuditTrimTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task With_no_retention_the_trim_removes_nothing_and_writes_nothing()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (host, now) = await StartAsync(owner, retention: null);
        await using var _ = host;
        await PlantAsync(owner, "thing.ancient", at: now.AddDays(-400));
        var audits = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        await TrimAsync(host);

        Assert.Equal(audits, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task With_a_retention_the_trim_removes_older_rows_and_records_it_once_and_a_second_run_writes_nothing()
    {
        var measured = new ConcurrentBag<long>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.audit.rows_trimmed")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measured.Add(value));
        listener.Start();

        var owner = await postgres.CreateDatabaseAsync();
        var (host, now) = await StartAsync(owner, retention: "120.00:00:00");
        await using var _ = host;
        await PlantAsync(owner, "thing.two_hundred", at: now.AddDays(-200));
        await PlantAsync(owner, "thing.one_thirty", at: now.AddDays(-130));
        await PlantAsync(owner, "thing.thirty", at: now.AddDays(-30));

        await TrimAsync(host);

        Assert.Equal(["thing.thirty"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'thing.%'", Cancel));
        var record = Assert.Single(await ColumnAsync(owner, """
            SELECT actor_type || '|' || target_type || '|' || coalesce(target_id, '-') || '|' || (diff -> 'after' ->> 'removed') || '|' || (diff -> 'after' ->> 'cutoff') || '|' || (diff -> 'before')::text
            FROM core.audit_events WHERE action = 'audit_log.trimmed'
            """, Cancel));
        var cutoff = now.AddDays(-120).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"system|audit_log|-|2|{cutoff}|null", record);
        var payload = Assert.Single(await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'audit_log.trimmed'", Cancel));
        Assert.Contains("\"removed\": 2", payload, StringComparison.Ordinal);
        Assert.Contains(measured, value => value == 2);
        Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Trimmed 2 audit events", StringComparison.Ordinal));

        await TrimAsync(host);
        Assert.Single(await ColumnAsync(owner, "SELECT id FROM core.audit_events WHERE action = 'audit_log.trimmed'", Cancel));
        Assert.Single(await ColumnAsync(owner, "SELECT id FROM core.outbox_events WHERE type = 'audit_log.trimmed'", Cancel));
    }

    [Fact]
    public async Task Twelve_thousand_old_rows_go_in_one_transaction_with_one_record()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (host, now) = await StartAsync(owner, retention: "90.00:00:00");
        await using var _ = host;
        await ExecuteAsync(owner, """
            INSERT INTO core.audit_events (id, actor_type, action, target_type, occurred_at)
            SELECT gen_random_uuid(), 'system', 'thing.bulk', 'thing', $1 - make_interval(secs => n)
            FROM generate_series(1, 12000) n
            """, Cancel, now.AddDays(-100).UtcDateTime);

        await TrimAsync(host);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'thing.bulk'", Cancel));
        Assert.Equal(["12000"], await ColumnAsync(owner, "SELECT diff -> 'after' ->> 'removed' FROM core.audit_events WHERE action = 'audit_log.trimmed'", Cancel));
    }

    [Fact]
    public async Task The_function_keeps_a_floor_of_90_days_whatever_cutoff_it_is_given()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (host, now) = await StartAsync(owner, retention: null);
        await using var _ = host;
        await PlantAsync(owner, "thing.old", at: now.AddDays(-91));
        await PlantAsync(owner, "thing.young", at: now.AddDays(-89));

        Assert.Equal(1, await ScalarAsync<int>(AppLoginOf(host, owner), "SELECT core.trim_audit_events(now(), 100)", Cancel));
        Assert.Equal(["thing.young"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'thing.%'", Cancel));

        // The gate the function turns on does not outlive it: a plain delete afterwards in the same session is refused.
        await AssertPostgresErrorAsync("23001", () => ExecuteAsync(owner, "DELETE FROM core.audit_events WHERE action = 'thing.young'", Cancel));
    }

    private static async Task<(OrvanoAppFactory Host, DateTimeOffset Now)> StartAsync(string owner, string? retention)
    {
        var now = new DateTimeOffset(DateTime.SpecifyKind(await ScalarAsync<DateTime>(owner, "SELECT now()", Cancel), DateTimeKind.Utc));
        var settings = retention is null ? null : new Dictionary<string, string> { ["Audit:Retention"] = retention };
        var host = await PipelineTestHost.Create(owner, settings: settings, clock: new ManualClock(now), consumers: false).StartAsync(Cancel);
        return (host, now);
    }

    private static async Task TrimAsync(OrvanoAppFactory host)
    {
        await host.EnqueueJobAsync(AuditJobs.Trim, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }
}
