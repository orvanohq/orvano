using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// What keeps a migration safe (spec 0028): confirm for drops, every shape and schema error at once, stale and racing
/// applies, expiry and discard, a failing statement rolling everything back, dry runs and replays (AC-9 to AC-13).
/// </summary>
public sealed class DbSafetyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_drop_needs_the_exact_confirm_list_and_runs_nothing_without_it()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"), AddColumn("posts", "title", "text"), CreateTable("tags"));

        var plan = await client.PlannedAsync(admin, project, Op("drop_column", "posts", new { column = "title" }), Op("drop_table", "tags"));
        Assert.True(plan.GetProperty("destructive").GetBoolean());
        Assert.Equal(["posts.title", "tags"], plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(["posts.title", "tags"], plan.GetProperty("warnings").EnumerateArray()
            .Where(w => w.GetProperty("kind").GetString() == "destructive").Select(w => w.GetProperty("target").GetString()));
        var id = plan.GetProperty("id").GetString()!;

        foreach (var confirm in new[] { null, L("tags"), L("tags", "posts.title", "extra"), L("posts.Title", "tags") })
        {
            var refused = await ProblemAsync(await client.ApplyAsync(admin, project, id, confirm), (HttpStatusCode)422, "db.confirmation_required");
            Assert.Contains("\"posts.title\"", refused.GetProperty("hint").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_tables WHERE schemaname = $1", Cancel, project));
        var applied = await JsonAsync(await client.ApplyAsync(admin, project, id, L("tags", "posts.title")), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, applied.GetProperty("version").GetInt32());
        Assert.Equal(["posts"], await ColumnAsync(owner, "SELECT tablename FROM pg_tables WHERE schemaname = $1", Cancel, project));

        var nothing = await client.PlannedAsync(admin, project, AddColumn("posts", "body", "text"));
        await ProblemAsync(await client.ApplyAsync(admin, project, nothing.GetProperty("id").GetString()!, L("posts")), (HttpStatusCode)422, "db.confirmation_required");
    }

    [Fact]
    public async Task Shape_errors_and_schema_errors_come_back_all_at_once_and_store_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"));

        var shape = await ProblemAsync(await client.PlanAsync(admin, project, [
            CreateTable("Posts"),
            CreateTable("migrations"),
            Op("make_table", "x"),
            AddColumn("posts", "a", "money"),
            Op("create_table", "x", new { column = "c" }),
            AddColumn("posts", "n", "integer", @default: 1.5),
            AddColumn("posts", "e", "enum", values: L("a", "a")),
            Op("add_column", "posts", new { column_type = "text" }),
        ]), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal([
            ("operations[0].table", "invalid_format"), ("operations[1].table", "reserved_name"), ("operations[2].type", "invalid_value"),
            ("operations[3].column_type", "invalid_value"), ("operations[4].column", "invalid"), ("operations[5].default", "invalid_value"),
            ("operations[6].values[1]", "duplicate"), ("operations[7].column", "required"),
        ], Errors(shape));

        var schema = await ProblemAsync(await client.PlanAsync(admin, project, [
            CreateTable("posts"),
            AddColumn("missing", "a", "text"),
            AddColumn("posts", "author_id", "relation", references: "authors"),
            Op("drop_index", "posts", new { index = "posts_nope_idx" }),
        ]), (HttpStatusCode)422, "db.migration_invalid");
        Assert.Equal(["operations[0].table", "operations[1].table", "operations[2].references", "operations[3].index"],
            Errors(schema).Select(e => e.Field));

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations WHERE status = 'planned'", Cancel));
    }

    [Fact]
    public async Task A_stale_plan_is_refused_and_discard_removes_a_plan()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"));

        var first = await client.PlannedAsync(admin, project, AddColumn("posts", "title", "text"));
        var second = await client.PlannedAsync(admin, project, AddColumn("posts", "body", "text"));
        await JsonAsync(await client.ApplyAsync(admin, project, first.GetProperty("id").GetString()!), HttpStatusCode.OK, Cancel);

        var secondId = second.GetProperty("id").GetString()!;
        Assert.True((await GetAsync(client, admin, project, secondId)).GetProperty("stale").GetBoolean());
        await ProblemAsync(await client.ApplyAsync(admin, project, secondId), HttpStatusCode.Conflict, "db.plan_stale");
        await ProblemAsync(await client.ApplyAsync(admin, project, first.GetProperty("id").GetString()!), HttpStatusCode.Conflict, "db.migration_not_planned");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{first.GetProperty("id").GetString()}", admin, project), Cancel),
            HttpStatusCode.Conflict, "db.migration_not_planned");

        using var discarded = await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{secondId}", admin, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, discarded.StatusCode);
        await ProblemAsync(await client.ApplyAsync(admin, project, secondId), HttpStatusCode.NotFound, "db.migration_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{secondId}", admin, project), Cancel),
            HttpStatusCode.NotFound, "db.migration_not_found");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'migration.discarded'", Cancel));
        Assert.Equal(2, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Two_racing_applies_on_one_base_let_exactly_one_through()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"));
        var a = await client.PlannedAsync(admin, project, AddColumn("posts", "a", "text"));
        var b = await client.PlannedAsync(admin, project, AddColumn("posts", "b", "text"));

        var responses = await Task.WhenAll(
            client.ApplyAsync(admin, project, a.GetProperty("id").GetString()!),
            client.ApplyAsync(admin, project, b.GetProperty("id").GetString()!));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        var code = (await JsonAsync(loser, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString();
        Assert.True(code is "db.plan_stale" or "db.apply_in_progress", code);
        Assert.Equal(2, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
        Assert.Equal(5, (await ColumnAsync(owner, ColumnsSql, Cancel, project, "posts")).Count);
    }

    [Fact]
    public async Task An_expired_plan_reads_expired_is_refused_and_can_still_be_discarded()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var plan = await client.PlannedAsync(admin, project, CreateTable("posts"));
        var id = plan.GetProperty("id").GetString()!;
        Assert.Equal(plan.GetProperty("created_at").GetDateTimeOffset() + TimeSpan.FromHours(24), plan.GetProperty("expires_at").GetDateTimeOffset());

        clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));

        Assert.Equal("expired", (await GetAsync(client, admin, project, id)).GetProperty("status").GetString());
        await ProblemAsync(await client.ApplyAsync(admin, project, id), HttpStatusCode.Conflict, "db.migration_expired");
        using var discarded = await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{id}", admin, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, discarded.StatusCode);
    }

    [Fact]
    public async Task A_failing_statement_rolls_the_whole_apply_back_and_the_plan_can_run_again()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"), AddColumn("posts", "title", "text"));
        await AsRoleAsync(host, project, "owner", "INSERT INTO posts (title) VALUES ('same'), ('same')");

        var plan = await client.PlannedAsync(admin, project, AddColumn("posts", "body", "text"), Op("create_index", "posts", new { columns = L("title"), unique = true }));
        var id = plan.GetProperty("id").GetString()!;
        var failingAt = plan.GetProperty("sql").EnumerateArray().Select(s => s.GetString()!).ToList()
            .FindIndex(s => s.StartsWith("CREATE UNIQUE INDEX", StringComparison.Ordinal));

        var failed = await ProblemAsync(await client.ApplyAsync(admin, project, id), (HttpStatusCode)422, "db.migration_failed");
        var error = Assert.Single(failed.GetProperty("errors").EnumerateArray());
        Assert.Equal($"sql[{failingAt}]", error.GetProperty("field").GetString());
        Assert.Equal("23505", error.GetProperty("code").GetString());

        Assert.Equal(1, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
        Assert.DoesNotContain("body text false", await ColumnAsync(owner, ColumnsSql, Cancel, project, "posts"));
        Assert.Equal("planned", (await GetAsync(client, admin, project, id)).GetProperty("status").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'migration.applied'", Cancel));

        await AsRoleAsync(host, project, "owner", "DELETE FROM posts WHERE ctid = (SELECT max(ctid) FROM posts)");
        var applied = await JsonAsync(await client.ApplyAsync(admin, project, id), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, applied.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task A_table_locked_elsewhere_fails_the_apply_on_the_lock_timeout_and_changes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"));
        var plan = await client.PlannedAsync(admin, project, AddColumn("posts", "title", "text"));

        await using var holder = new Npgsql.NpgsqlConnection(postgres.SuperuserFor(owner));
        await holder.OpenAsync(Cancel);
        await using var hold = await holder.BeginTransactionAsync(Cancel);
        await using (var lockTable = new Npgsql.NpgsqlCommand($"LOCK TABLE \"{project}\".\"posts\" IN ACCESS SHARE MODE", holder, hold))
        {
            await lockTable.ExecuteNonQueryAsync(Cancel);
        }

        var failed = await ProblemAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), (HttpStatusCode)422, "db.migration_failed");
        Assert.Equal("55P03", Assert.Single(failed.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
        await hold.RollbackAsync(Cancel);

        Assert.Equal(1, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
        Assert.Equal(4, (await ColumnAsync(owner, ColumnsSql, Cancel, project, "posts")).Count);
        Assert.Equal(2, (await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.OK, Cancel)).GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task A_json_default_postgres_would_reorder_or_rewrite_still_applies_as_planned()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // jsonb sorts keys by length and rewrites 1e2 as 100; the stored plan must keep the text, or apply sees a new plan.
        var @default = JsonDocument.Parse("""{"qq": "a'b\\c $$;", "n": [1, 2.50, 1e2], "\u00fc": null}""").RootElement;
        var plan = await client.PlannedAsync(admin, project, CreateTable("things"), AddColumn("things", "j", "json", @default: @default));
        var applied = await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.OK, Cancel);

        Assert.Equal(1, applied.GetProperty("version").GetInt32());
        Assert.Equal(["True"], await AsRoleAsync(host, project, "owner",
            """INSERT INTO things DEFAULT VALUES RETURNING j = '{"qq": "a''b\\c $$;", "n": [1, 2.50, 100], "ü": null}'::jsonb"""));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations WHERE status = 'applied'", Cancel));
    }

    [Fact]
    public async Task Dry_runs_store_nothing_and_an_apply_dry_run_reports_the_sql_it_ran()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var dryPlan = await JsonAsync(await client.PlanAsync(admin, project, [CreateTable("posts")], dryRun: true), HttpStatusCode.OK, Cancel);
        Assert.True(dryPlan.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, dryPlan.GetProperty("status").GetInt32());
        Assert.Equal("planned", dryPlan.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal("migration.planned", Assert.Single(dryPlan.GetProperty("effects").GetProperty("events").EnumerateArray()).GetProperty("type").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations", Cancel));

        var plan = await client.PlannedAsync(admin, project, CreateTable("posts"));
        var id = plan.GetProperty("id").GetString()!;
        var dryApply = await JsonAsync(await client.ApplyAsync(admin, project, id, dryRun: true), HttpStatusCode.OK, Cancel);
        Assert.Equal(200, dryApply.GetProperty("status").GetInt32());
        Assert.Equal("applied", dryApply.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal(plan.GetProperty("sql").EnumerateArray().Select(s => s.GetString()),
            dryApply.GetProperty("effects").GetProperty("sql").EnumerateArray().Select(s => s.GetString()));

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_tables WHERE schemaname = $1", Cancel, project));
        Assert.Equal("planned", (await GetAsync(client, admin, project, id)).GetProperty("status").GetString());
        Assert.Equal(0, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'migration.applied'", Cancel));
    }

    [Fact]
    public async Task An_idempotency_key_replays_plan_and_apply()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        HttpRequestMessage Plan()
        {
            var request = InProject(HttpMethod.Post, "/v1/db/default/migrations", admin, project, new { operations = new[] { CreateTable("posts") } });
            request.Headers.Add("Idempotency-Key", "plan-1");
            return request;
        }

        var first = await JsonAsync(await client.SendAsync(Plan(), Cancel), HttpStatusCode.Created, Cancel);
        using var again = await client.SendAsync(Plan(), Cancel);
        Assert.Equal("true", again.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(first.GetProperty("id").GetString(), (await JsonAsync(again, HttpStatusCode.Created, Cancel)).GetProperty("id").GetString());

        var id = first.GetProperty("id").GetString()!;
        HttpRequestMessage Apply()
        {
            var request = InProject(HttpMethod.Post, $"/v1/db/default/migrations/{id}/apply", admin, project, new { });
            request.Headers.Add("Idempotency-Key", "apply-1");
            return request;
        }

        await JsonAsync(await client.SendAsync(Apply(), Cancel), HttpStatusCode.OK, Cancel);
        using var replay = await client.SendAsync(Apply(), Cancel);
        Assert.Equal("true", replay.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal("applied", (await JsonAsync(replay, HttpStatusCode.OK, Cancel)).GetProperty("status").GetString());
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, TestSession session, string project, string id) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{id}", session, project), Cancel), HttpStatusCode.OK, Cancel);

    private static List<(string Field, string Code)> Errors(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString()!, e.GetProperty("code").GetString()!))];
}
