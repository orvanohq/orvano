using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0094, AC-17 and AC-20: each database's SQL console login, the startup repair, and a project delete that leaves nothing.</summary>
public sealed class DatabaseLifecycleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-17
    [Fact]
    public async Task Each_database_has_its_own_sql_login_that_never_reads_another_database()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("posts"), AddColumn("posts", "title", "text"));
        await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/default/posts", key, project, new { title = "in default" }), Cancel);
        await CreateAsync(client, key, project, "shop");
        await MigrateInAsync(client, admin, project, "shop", CreateTable("posts"), AddColumn("posts", "sku", "text"));
        await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/shop/posts", key, project, new { sku = "A-1" }), Cancel);

        // The same unqualified name answers each database's own table.
        Assert.Equal([["in default"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM posts")));
        Assert.Equal([["A-1"]], RowsOf(await RunInAsync(client, admin, project, "shop", "SELECT sku FROM posts")));

        // shop's login is refused default's schema.
        var refused = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/shop/sql", admin, project, new { sql = $"SELECT title FROM \"{project}\".posts" }), Cancel),
            HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Contains("permission denied", refused.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["default ok", "shop ok", "shop failed"],
            (await SqlAuditsAsync(owner, project)).Select(a => $"{a.GetProperty("database").GetString()} {a.GetProperty("outcome").GetString()}"));
    }

    // covers: AC-20
    [Fact]
    public async Task The_startup_repair_makes_a_lost_schema_and_login_again()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        var shop = DatabaseId.Parse(await CreateAsync(client, key, project, "shop"), null);
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"), AddColumn("orders", "total", "integer"));
        var superuser = postgres.SuperuserFor(owner);
        var schema = ProjectSchema.SchemaName(ProjectId.Parse(project, null), shop);
        var login = ProjectSchema.SqlRole(ProjectId.Parse(project, null), shop);

        // A dropped login and policy come back.
        await ExecuteAsync(superuser, $"DROP OWNED BY \"{login}\"", Cancel);
        await ExecuteAsync(superuser, $"DROP ROLE \"{login}\"", Cancel);
        await RepairAsync(host);
        Assert.Equal([[(string?)null]], RowsOf(await RunInAsync(client, admin, project, "shop", "SELECT max(total)::text FROM orders")));

        // A dropped schema comes back empty: its tables are gone.
        await ExecuteAsync(superuser, $"DROP SCHEMA \"{schema}\" CASCADE", Cancel);
        await RepairAsync(host);
        Assert.Single(await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname = $1", Cancel, schema));
        Assert.Contains($"The schema of database {shop}", host.Logs.AllText, StringComparison.Ordinal);
        Assert.Equal([["0"]], RowsOf(await RunInAsync(client, admin, project, "shop", "SELECT count(*)::text FROM pg_tables WHERE schemaname = current_schema()")));
    }

    // covers: AC-20
    [Fact]
    public async Task A_project_delete_leaves_no_schema_or_role_of_any_database()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("posts"));
        await CreateAsync(client, key, project, "shop");
        await CreateAsync(client, key, project, "analytics");
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"));
        await client.RunSqlAsync(admin, project, "SELECT 1");
        var pattern = "^" + project + "(_|$)";
        Assert.Equal(3, (await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname ~ $1", Cancel, pattern)).Count);
        Assert.Equal(5, (await ColumnAsync(owner, "SELECT rolname::text FROM pg_roles WHERE rolname ~ $1", Cancel, pattern)).Count);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        Assert.Empty(await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname ~ $1", Cancel, pattern));
        Assert.Empty(await ColumnAsync(owner, "SELECT rolname::text FROM pg_roles WHERE rolname ~ $1", Cancel, pattern));
    }

    private static async Task RepairAsync(OrvanoAppFactory host)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseRepair>().RepairAllAsync(Cancel);
    }

    private static async Task<System.Text.Json.JsonElement> RunInAsync(HttpClient client, TestSession admin, string project, string database, string sql) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/sql", admin, project, new { sql }), Cancel), HttpStatusCode.OK, Cancel);

    private static async Task<string> CreateAsync(HttpClient client, string key, string project, string name) =>
        (await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;

    private static async Task MigrateInAsync(HttpClient client, TestSession admin, string project, string database, params object[] operations)
    {
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations", admin, project, new { operations }), Cancel),
            HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
    }
}
