using System.Net;
using System.Text.Json;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The thread of spec 0094: a key creates a database, a member migrates a table in it, a user writes a row through its
/// own path, and nothing of it reaches <c>default</c>.
/// </summary>
public sealed class DatabasesThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_creates_a_database_whose_tables_and_rows_stay_its_own()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);

        var response = await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "analytics" }), Cancel);
        var created = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Equal("/v1/databases/analytics", response.Headers.Location?.OriginalString);
        Assert.Equal("analytics", created.GetProperty("name").GetString());
        Assert.Equal("postgres", created.GetProperty("type").GetString());
        Assert.False(created.GetProperty("default").GetBoolean());
        Assert.Equal(0, created.GetProperty("table_count").GetInt32());
        var databaseId = DatabaseId.Parse(created.GetProperty("id").GetString()!, null);
        var projectId = ProjectId.Parse(project, null);
        Assert.False(databaseId.IsDefaultOf(projectId));

        // AC-5 and AC-12: its own schema and SQL login, named from the IDs.
        var schema = ProjectSchema.SchemaName(projectId, databaseId);
        Assert.Equal([schema], await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname = $1", Cancel, schema));
        Assert.Equal([schema + "_sql"], await ColumnAsync(owner, "SELECT rolname::text FROM pg_roles WHERE rolname = $1", Cancel, schema + "_sql"));

        // A member migrates a table in it; default stays empty.
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/analytics/migrations", admin, project, new
        {
            operations = new[]
            {
                CreateTable("events"), AddColumn("events", "title", "text"),
                SetRules("events", read: ["any"], create: ["users"]),
            },
        }), Cancel), HttpStatusCode.Created, Cancel);
        var migration = plan.GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/analytics/migrations/{migration}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
        var analytics = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/analytics/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1, analytics.GetProperty("version").GetInt32());
        Assert.Equal(["events"], analytics.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var fallback = await client.SchemaAsync(admin, project);
        Assert.Equal(0, fallback.GetProperty("version").GetInt32());
        Assert.Empty(fallback.GetProperty("tables").EnumerateArray());

        // AC-13: a migration ID is global, and another database's path does not find it.
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{migration}", admin, project), Cancel),
            HttpStatusCode.NotFound, "db.migration_not_found");

        // A user writes a row through the database's own path.
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var inserted = await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/analytics/events", user.AccessToken, project, new { title = "opened" }), Cancel);
        var row = await JsonAsync(inserted, HttpStatusCode.Created, Cancel);
        Assert.Equal($"/v1/db/analytics/events/{row.GetProperty("id").GetString()}", inserted.Headers.Location?.OriginalString);
        var listed = await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/db/analytics/events", project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Single(listed.GetProperty("data").EnumerateArray());
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/default/events", key, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");

        // The events name the database.
        var made = Assert.Single(await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1 AND type = 'database.created'", Cancel, projectId.Value));
        using (var document = JsonDocument.Parse(made))
        {
            Assert.Equal(databaseId.ToString(), document.RootElement.GetProperty("database_id").GetString());
            Assert.Equal("analytics", document.RootElement.GetProperty("name").GetString());
            Assert.Equal("postgres", document.RootElement.GetProperty("type").GetString());
        }

        Assert.Equal(["database.created api_key database"], await ColumnAsync(owner,
            "SELECT action || ' ' || actor_type || ' ' || target_type FROM core.audit_events WHERE project_id = $1 AND action = 'database.created'", Cancel, projectId.Value));
        var payload = Assert.Single(await PayloadsAsync(owner, project, "db.row.created"));
        Assert.Equal("analytics", payload.GetProperty("database").GetString());
        Assert.Equal(databaseId.ToString(), payload.GetProperty("database_id").GetString());
    }

    [Fact]
    public async Task A_create_checks_the_name_and_type_and_an_unknown_database_is_not_found()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);

        async Task<JsonElement> CreateAsync(object body, HttpStatusCode status, string code) =>
            await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, body), Cancel), status, code);

        Assert.Equal(["body name invalid_name"], Errors(await CreateAsync(new { name = "Shop" }, HttpStatusCode.BadRequest, "request.validation_failed")));
        Assert.Equal(["body name invalid_name"], Errors(await CreateAsync(new { name = new string('a', 33) }, HttpStatusCode.BadRequest, "request.validation_failed")));
        foreach (var reserved in new[] { "databases", "backups", "restores", "tables", "migrations", "schema", "transactions", "types", "sql", "orvano_x", "pg_x" })
        {
            Assert.Equal(["body name reserved_name"], Errors(await CreateAsync(new { name = reserved }, HttpStatusCode.BadRequest, "request.validation_failed")));
        }

        Assert.Equal(["body type unsupported_type"], Errors(await CreateAsync(new { name = "shop", type = "mongodb" }, HttpStatusCode.BadRequest, "request.validation_failed")));
        await CreateAsync(new { name = "default" }, HttpStatusCode.Conflict, "db.database_exists");
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "shop", type = "postgres" }), Cancel), HttpStatusCode.Created, Cancel);
        await CreateAsync(new { name = "shop" }, HttpStatusCode.Conflict, "db.database_exists");

        // AC-11: a name the project lacks, or one that is not a name, is not found on every per database path.
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/nope/schema", admin, project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/db/nope/events", project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/Bad-Name/migrations", admin, project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");

        // A dry run makes nothing.
        var dry = WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "draft" });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var answered = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(answered.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, answered.GetProperty("status").GetInt32());
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/draft/schema", admin, project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");
        // Only shop's schema exists beside the project's own.
        Assert.Single(await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname ~ $1", Cancel,
            "^" + ProjectId.Parse(project, null) + "_[0-9a-z]{26}$"));
    }
}
