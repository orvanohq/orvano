using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0028: plan, apply, a real table under the owner role, the schema document (AC-1 to AC-3, AC-14).</summary>
public sealed class DbThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_plan_stores_the_sql_and_an_apply_makes_a_real_table_with_system_columns()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var plan = await JsonAsync(await client.PlanAsync(admin, project, [CreateTable("posts"), AddColumn("posts", "title", "text", required: true)], "add posts"),
            HttpStatusCode.Created, Cancel);

        Assert.StartsWith("mig_", plan.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("planned", plan.GetProperty("status").GetString());
        Assert.False(plan.GetProperty("stale").GetBoolean());
        Assert.False(plan.GetProperty("destructive").GetBoolean());
        Assert.Equal(0, plan.GetProperty("base_version").GetInt32());
        Assert.Equal(JsonValueKind.Null, plan.GetProperty("version").ValueKind);
        Assert.Equal(["posts"], plan.GetProperty("tables").EnumerateArray().Select(t => t.GetString()));
        Assert.Contains(plan.GetProperty("sql").EnumerateArray(), s => s.GetString()!.StartsWith($"CREATE TABLE \"{project}\".\"posts\"", StringComparison.Ordinal));
        Assert.Equal("account", plan.GetProperty("planned_by").GetProperty("type").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_tables WHERE schemaname = $1", Cancel, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.schemas", Cancel));

        var applied = await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.OK, Cancel);

        Assert.Equal("applied", applied.GetProperty("status").GetString());
        Assert.Equal(1, applied.GetProperty("version").GetInt32());
        Assert.Equal($"{project}_owner", await ScalarAsync<string>(owner, "SELECT tableowner FROM pg_tables WHERE schemaname = $1 AND tablename = 'posts'", Cancel, project));
        Assert.Equal(["id uuid true", "created_at timestamp with time zone true", "updated_at timestamp with time zone true", "owner_id uuid false", "title text true"],
            await ColumnAsync(owner, ColumnsSql, Cancel, project, "posts"));

        var id = (await AsRoleAsync(host, project, "owner", "INSERT INTO posts (title) VALUES ('Hello') RETURNING id")).Single()!;
        Assert.Equal('7', id[14]);
        var stamps = await AsRoleAsync(host, project, "owner", "SELECT created_at = updated_at FROM posts");
        Assert.Equal(["True"], stamps);
        await AsRoleAsync(host, project, "owner", "UPDATE posts SET title = 'Hi'");
        Assert.Equal(["True"], await AsRoleAsync(host, project, "owner", "SELECT updated_at > created_at FROM posts"));

        var schema = await client.SchemaAsync(admin, project);
        Assert.Equal(1, schema.GetProperty("version").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, schema.GetProperty("updated_at").ValueKind);
        var table = Assert.Single(schema.GetProperty("tables").EnumerateArray());
        Assert.Equal(["id", "created_at", "updated_at", "owner_id", "title"], table.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(["posts_owner_id_idx"], table.GetProperty("indexes").EnumerateArray().Select(c => c.GetProperty("name").GetString()));

        Assert.Equal(["migration.planned", "migration.applied"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'migration.%' ORDER BY occurred_at, type DESC", Cancel));
        Assert.Equal(["migration.applied", "migration.planned"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'migration.%' ORDER BY action", Cancel));
    }

    [Fact]
    public async Task The_api_role_sees_no_rows_yet_but_can_make_ids_and_cannot_create_a_table()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("posts"), AddColumn("posts", "title", "text"));
        await AsRoleAsync(host, project, "owner", "INSERT INTO posts (title) VALUES ('Hello')");

        Assert.Empty(await AsRoleAsync(host, project, "api", "SELECT id FROM posts"));
        Assert.Single(await AsRoleAsync(host, project, "api", $"SELECT \"{project}\".orvano_uuid_v7()"));
        await AssertPostgresErrorAsync("42501", () => AsRoleAsync(host, project, "api", "INSERT INTO posts (title) VALUES ('x')"));
        await AssertPostgresErrorAsync("42501", () => AsRoleAsync(host, project, "api", "CREATE TABLE sneaky (id int)"));
        Assert.Equal(["true|false"], await ColumnAsync(owner, "SELECT relrowsecurity || '|' || relforcerowsecurity FROM pg_class WHERE relname = 'posts' AND relnamespace = $1::regnamespace", Cancel, project));
        // The one policy is the SQL console's (spec 0039), and it names only the console's login, never the api role.
        Assert.Equal([$"orvano_console_read|{{{project}_sql}}"], await ColumnAsync(owner, "SELECT policyname || '|' || roles::text FROM pg_policies WHERE schemaname = $1", Cancel, project));
    }
}
