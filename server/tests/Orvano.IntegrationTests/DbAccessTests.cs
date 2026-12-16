using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Database.Cleanup;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Reads, who may call what, a deleted project, the trim, the open plan limit and the meter of spec 0028
/// (AC-14, AC-15, AC-17 to AC-20).
/// </summary>
public sealed class DbAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_list_newest_first_page_and_filter_by_status_and_tables_read_one_by_one()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var applied = (await client.MigrateAsync(admin, project, CreateTable("posts"))).GetProperty("id").GetString();
        var planned = (await client.PlannedAsync(admin, project, AddColumn("posts", "title", "text"))).GetProperty("id").GetString();
        var latest = (await client.PlannedAsync(admin, project, AddColumn("posts", "body", "text"))).GetProperty("id").GetString();

        var all = await ListAsync(client, admin, project, "limit=2");
        Assert.Equal([latest, planned], Ids(all));
        var rest = await ListAsync(client, admin, project, $"limit=2&cursor={all.GetProperty("next_cursor").GetString()}");
        Assert.Equal([applied], Ids(rest));
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("next_cursor").ValueKind);
        Assert.Equal([applied], Ids(await ListAsync(client, admin, project, "status=applied")));
        Assert.Equal([latest, planned], Ids(await ListAsync(client, admin, project, "status=planned")));
        Assert.Empty(Ids(await ListAsync(client, admin, project, "status=expired")));

        var table = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/posts", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("posts", table.GetProperty("name").GetString());
        Assert.True(table.GetProperty("columns").EnumerateArray().All(c => c.GetProperty("system").GetBoolean()));
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/nope", admin, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/Bad-Name", admin, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");

        var empty = await client.SchemaAsync(admin, await client.CreateProjectIdAsync(admin, "Empty", Cancel));
        Assert.Equal(0, empty.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("updated_at").ValueKind);
        Assert.Empty(empty.GetProperty("tables").EnumerateArray());
    }

    [Fact]
    public async Task A_viewer_reads_but_cannot_change_keys_are_refused_and_another_projects_migration_is_not_found()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var plan = await client.PlannedAsync(admin, project, CreateTable("posts"));
        var id = plan.GetProperty("id").GetString()!;
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{id}", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await client.SchemaAsync(viewer, project);
        await ProblemAsync(await client.PlanAsync(viewer, project, [CreateTable("tags")]), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.ApplyAsync(viewer, project, id), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{id}", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/db/default/schema", secret), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{id}", admin, other), Cancel), HttpStatusCode.NotFound, "db.migration_not_found");
        await ProblemAsync(await client.ApplyAsync(admin, other, id), HttpStatusCode.NotFound, "db.migration_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{id}", admin, other), Cancel), HttpStatusCode.NotFound, "db.migration_not_found");
    }

    [Fact]
    public async Task Deleting_a_project_forgets_its_migrations_and_keeps_the_others()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("db_projects", Cancel);
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        foreach (var project in new[] { gone, kept })
        {
            await client.MigrateAsync(admin, project, CreateTable("posts"));
            await client.PlannedAsync(admin, project, AddColumn("posts", "title", "text"));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await ProblemAsync(await client.PlanAsync(admin, gone, [CreateTable("tags")]), HttpStatusCode.NotFound, "project.not_found");
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("db_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        foreach (var table in new[] { "db_meta.schemas", "db_meta.migrations" })
        {
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, gone));
            Assert.NotEqual(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, kept));
        }
    }

    [Fact]
    public async Task The_trim_removes_plans_expired_over_a_week_keeps_applied_ones_and_writes_no_event()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var applied = (await client.MigrateAsync(admin, project, CreateTable("posts"))).GetProperty("id").GetString();
        await client.PlannedAsync(admin, project, AddColumn("posts", "old", "text"));
        clock.Advance(TimeSpan.FromDays(2));
        var recent = (await client.PlannedAsync(admin, project, AddColumn("posts", "recent", "text"))).GetProperty("id").GetString();
        clock.Advance(TimeSpan.FromDays(6) + TimeSpan.FromHours(1));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        await host.EnqueueJobAsync(DatabaseJobs.TrimMigrations, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([recent, applied], Ids(await ListAsync(client, admin, project, "limit=10")));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        await host.Scheduler().SyncCodeSchedulesAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name = 'db.migrations.trim' AND cron = '40 3 * * *'", Cancel));
    }

    [Fact]
    public async Task At_most_100_open_plans_and_stale_plans_do_not_count()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var first = (await client.PlannedAsync(admin, project, CreateTable("posts"))).GetProperty("id").GetString()!;
        for (var i = 1; i < 100; i++)
        {
            await client.PlannedAsync(admin, project, CreateTable($"t{i}"));
        }

        await ProblemAsync(await client.PlanAsync(admin, project, [CreateTable("more")]), HttpStatusCode.Conflict, "db.limit_reached");

        await JsonAsync(await client.ApplyAsync(admin, project, first), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.PlanAsync(admin, project, [CreateTable("more")]), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task Plans_applies_failures_and_discards_are_measured()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.db.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"), AddColumn("posts", "title", "text"));
        await AsRoleAsync(host, project, "owner", "INSERT INTO posts (title) VALUES ('same'), ('same')");
        var failing = (await client.PlannedAsync(admin, project, Op("create_index", "posts", new { columns = L("title"), unique = true }))).GetProperty("id").GetString()!;
        await ProblemAsync(await client.ApplyAsync(admin, project, failing), (HttpStatusCode)422, "db.migration_failed");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{failing}", admin, project), Cancel)).StatusCode);

        Assert.Contains("orvano.db.migrations outcome=planned", measured);
        Assert.Contains("orvano.db.migrations outcome=applied", measured);
        Assert.Contains("orvano.db.migrations outcome=failed", measured);
        Assert.Contains("orvano.db.migrations outcome=discarded", measured);
        Assert.Contains("orvano.db.migration.duration outcome=applied", measured);
        Assert.Contains("orvano.db.migration.duration outcome=failed", measured);
    }

    private static async Task<JsonElement> ListAsync(HttpClient client, TestSession session, string project, string query) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations?{query}", session, project), Cancel), HttpStatusCode.OK, Cancel);

    private static List<string?> Ids(JsonElement page) =>
        [.. page.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString())];
}
