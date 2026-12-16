using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0094, AC-10 and AC-28: a database is reached only by its own project, each database keeps its own tables,
/// rules and version, and the paths without a database are gone.
/// </summary>
public sealed class DatabaseIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-28 (another project's database is never named), AC-11 (the name resolves in the caller's project only)
    [Fact]
    public async Task Another_project_never_reaches_a_database_by_its_name()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (first, firstKey) = await client.RowsProjectAsync(admin);
        var second = await client.CreateProjectIdAsync(admin, "Other rows", Cancel);
        var (_, secondKey) = await client.CreateKeyAsync(admin, second, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);

        var made = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", firstKey, first, new { name = "analytics" }), Cancel),
            HttpStatusCode.Created, Cancel);
        await MigrateInAsync(client, admin, first, "analytics",
            CreateTable("events"), AddColumn("events", "title", "text"), SetRules("events", read: ["any"], create: ["any"]));
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/analytics/events", firstKey, first, new { title = "first only" }), Cancel),
            HttpStatusCode.Created, Cancel);

        // The second project has no analytics: every caller of it gets not found, on every surface.
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/analytics/events", secondKey, second), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/db/analytics/events", second), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/analytics/schema", admin, second), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/databases/analytics", secondKey, second), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");

        // The same name in the second project is a database of its own: another ID, no tables, no rows.
        var own = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", secondKey, second, new { name = "analytics" }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.NotEqual(made.GetProperty("id").GetString(), own.GetProperty("id").GetString());
        var schema = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/analytics/schema", admin, second), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, schema.GetProperty("version").GetInt32());
        Assert.Empty(schema.GetProperty("tables").EnumerateArray());
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/analytics/events", secondKey, second), Cancel),
            HttpStatusCode.NotFound, "db.table_not_found");

        // The first project's key cannot reach the second project's database by naming that project.
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/analytics/events", firstKey, second), Cancel),
            HttpStatusCode.Forbidden, "project.mismatch");
    }

    // covers: AC-28 (a request in one database never sees another's tables, rules or version), AC-13
    [Fact]
    public async Task Each_database_keeps_its_own_tables_rules_and_version()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
            CreateTable("posts"), AddColumn("posts", "title", "text"), SetRules("posts", read: ["any"], create: ["any"]));
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "archive" }), Cancel),
            HttpStatusCode.Created, Cancel);

        var archive = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/archive/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, archive.GetProperty("version").GetInt32());
        Assert.Empty(archive.GetProperty("tables").EnumerateArray());

        // A table of the same name in archive, with no rules: closed to guests there, open in default.
        await MigrateInAsync(client, admin, project, "archive", CreateTable("posts"), AddColumn("posts", "title", "text"));
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/db/default/posts", project, new { title = "open" }), Cancel),
            HttpStatusCode.Created, Cancel);
        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/db/archive/posts", project), Cancel),
            HttpStatusCode.NotFound, "db.table_not_found");
        var open = await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/db/default/posts", project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Single(open.GetProperty("data").EnumerateArray());

        // The key bypasses rules, and still sees only archive's own rows.
        var archived = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/archive/posts", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(archived.GetProperty("data").EnumerateArray());

        // Each database counts its own versions.
        Assert.Equal(1, (await client.SchemaAsync(admin, project)).GetProperty("version").GetInt32());
        var after = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/archive/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1, after.GetProperty("version").GetInt32());
        var rules = Assert.Single(after.GetProperty("tables").EnumerateArray()).GetProperty("rules");
        Assert.Empty(rules.GetProperty("read").EnumerateArray());
    }

    // covers: AC-10 (the paths without a database answer 404 like any unknown route)
    [Fact]
    public async Task The_paths_without_a_database_are_gone()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/v1/db/schema"), (HttpMethod.Get, "/v1/db/types?lang=ts"), (HttpMethod.Post, "/v1/db/migrations"),
                     (HttpMethod.Post, "/v1/db/sql"),
                 })
        {
            var response = await client.SendAsync(ContractCheck.Skip(InProject(method, path, admin, project, method == HttpMethod.Post ? new { } : null)), Cancel);
            Assert.Equal("route.not_found", (await JsonAsync(response, HttpStatusCode.NotFound, Cancel)).GetProperty("code").GetString());
        }

        // An old row or transaction path now reads its first part as a database name, which no project can have.
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/tables/posts", key, project), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/transactions/run", key, project, new { title = "x" }), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
    }

    private static async Task MigrateInAsync(HttpClient client, TestSession admin, string project, string database, params object[] operations)
    {
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations", admin, project, new { operations }), Cancel),
            HttpStatusCode.Created, Cancel);
        var confirm = plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()!).ToArray();
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project,
            new { confirm }), Cancel), HttpStatusCode.OK, Cancel);
    }
}
