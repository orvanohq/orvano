using System.Net;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0094, AC-7 to AC-9: a database delete with confirm, default kept, and an agent's delete through a person's approval.</summary>
public sealed class DatabaseDeleteTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Decision = "SELECT status || ':' || coalesce(void_reason, '') FROM ai.approvals WHERE core.typeid('apr', id) = $1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-7, AC-9
    [Fact]
    public async Task A_key_deletes_a_database_with_confirm_and_its_name_is_free_again()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        var created = await CreateAsync(client, key, project, "shop");
        var shop = DatabaseId.Parse(created, null);
        var projectId = ProjectId.Parse(project, null);
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"), AddColumn("orders", "total", "integer"));
        await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/shop/orders", key, project, new { total = 3 }), Cancel);

        // A missing or wrong confirm and default are refused and change nothing.
        var missing = await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop", key, project), Cancel),
            (HttpStatusCode)422, "db.confirmation_required");
        Assert.Contains("confirm=shop", missing.GetProperty("hint").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shops", key, project), Cancel),
            (HttpStatusCode)422, "db.confirmation_required");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/default?confirm=default", key, project), Cancel),
            HttpStatusCode.Conflict, "db.database_protected");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/nope?confirm=nope", key, project), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");

        // A dry run takes the locks and rolls back.
        var dry = WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        var schema = ProjectSchema.SchemaName(projectId, shop);
        Assert.Single(await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname = $1", Cancel, schema));

        var deleted = await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await ColumnAsync(owner, "SELECT nspname::text FROM pg_namespace WHERE nspname = $1", Cancel, schema));
        Assert.Empty(await ColumnAsync(owner, "SELECT rolname::text FROM pg_roles WHERE rolname = $1", Cancel, schema + "_sql"));
        Assert.Equal(["0 0 0"], await ColumnAsync(owner, """
            SELECT (SELECT count(*) FROM db_meta.databases WHERE id = $1) || ' ' || (SELECT count(*) FROM db_meta.schemas WHERE database_id = $1)
                || ' ' || (SELECT count(*) FROM db_meta.migrations WHERE database_id = $1)
            """, Cancel, shop.Value));
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/shop/orders", key, project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");

        var payload = Assert.Single(await ColumnAsync(owner,
            "SELECT jsonb_build_array(payload->'database_id', payload->'name', payload->'type', payload->'tables', (SELECT array_agg(k ORDER BY k) FROM jsonb_object_keys(payload) k))::text FROM core.outbox_events WHERE project_id = $1 AND type = 'database.deleted'", Cancel, projectId.Value));
        Assert.Equal($$"""["{{shop}}", "shop", "postgres", ["orders"], ["database_id", "name", "tables", "type"]]""", payload);
        Assert.Equal(["database.deleted api_key database"], await ColumnAsync(owner,
            "SELECT action || ' ' || actor_type || ' ' || target_type FROM core.audit_events WHERE project_id = $1 AND action = 'database.deleted'", Cancel, projectId.Value));

        // The name is free again, as a new database with a new ID and no tables.
        var again = DatabaseId.Parse(await CreateAsync(client, key, project, "shop"), null);
        Assert.NotEqual(shop, again);
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/db/shop/orders", key, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");
    }

    // covers: AC-9
    [Fact]
    public async Task Members_delete_by_role_and_a_viewer_and_a_user_never_reach_the_databases()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        await CreateAsync(client, key, project, "shop");
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/databases", viewer, project, new { name = "other" }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop", viewer, project), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/databases", user.AccessToken, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var listed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/databases", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["default", "shop"], listed.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("name").GetString()));

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, "/v1/db/databases/default?confirm=default", admin, project), Cancel),
            HttpStatusCode.Conflict, "db.database_protected");
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop", admin, project), Cancel)).StatusCode);
    }

    // covers: AC-8
    [Fact]
    public async Task An_agents_delete_waits_for_a_person_and_a_changed_schema_voids_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        await CreateAsync(client, key, project, "shop");
        await CreateAsync(client, key, project, "logs");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);

        // An agent never reaches DELETE, a person never asks, and default is never asked for.
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop", agent), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        // The server twin takes an agent token by scope, and refuses it in the handler (review blocker, AC-8).
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", agent), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/databases/shop", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/databases/shop/request_delete", admin, project, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/databases/default/request_delete", agent, json: new { }), Cancel),
            HttpStatusCode.Conflict, "db.database_protected");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/databases/nope/request_delete", agent, json: new { }), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");

        var shop = await AskAsync(client, agent, "shop");
        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{shop}", developer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("database_delete", seen.GetProperty("kind").GetString());
        Assert.Equal("Delete database shop", seen.GetProperty("title").GetString());

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{shop}/approve", developer, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/shop/schema", admin, project), Cancel), HttpStatusCode.NotFound, "db.database_not_found");
        Assert.Equal($"account|{shop}", await ScalarAsync<string>(owner,
            "SELECT actor_type || '|' || (payload->>'approval_id') FROM core.outbox_events WHERE type = 'database.deleted'", Cancel));

        // A migration in between changes what the person was shown.
        var logs = await AskAsync(client, agent, "logs");
        await MigrateInAsync(client, admin, project, "logs", CreateTable("lines"));
        var stale = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{logs}/approve", developer, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("target_changed", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("voided:target_changed", await ScalarAsync<string>(owner, Decision, Cancel, logs));
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/logs/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
    }

    // covers: AC-7 (review finding: the busy and apply refusals had no test)
    [Fact]
    public async Task A_held_database_row_answers_busy_and_a_held_schema_answers_apply_in_progress_and_nothing_changes()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Database:Databases:DeleteLockTimeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        var shop = DatabaseId.Parse(await CreateAsync(client, key, project, "shop"), null);
        var projectId = ProjectId.Parse(project, null);
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"));

        // A request holding the database row (a plan being stored) outlasts the lock timeout: busy, retry later.
        await HoldingAsync(owner, "SELECT 1 FROM db_meta.databases WHERE project_id = $1 AND id = $2 FOR SHARE", projectId, shop, async () =>
        {
            var busy = await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel);
            Assert.Equal("5", busy.Headers.GetValues("Retry-After").Single());
            await ProblemAsync(busy, HttpStatusCode.Conflict, "db.database_busy");
        });

        // A migration apply holding the schema row: the delete does not wait for it.
        await HoldingAsync(owner, "SELECT 1 FROM db_meta.schemas WHERE project_id = $1 AND database_id = $2 FOR UPDATE", projectId, shop, async () =>
        {
            var applying = await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel);
            Assert.Equal("5", applying.Headers.GetValues("Retry-After").Single());
            await ProblemAsync(applying, HttpStatusCode.Conflict, "db.apply_in_progress");
        });

        // Neither refusal changed anything, and the delete runs once nothing holds the database.
        var schema = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/shop/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("orders", schema.GetProperty("tables")[0].GetProperty("name").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'database.deleted'", Cancel));
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel)).StatusCode);
    }

    // covers: AC-11 (review finding: a plan stored for a database a delete had just removed)
    [Fact]
    public async Task A_plan_waits_for_no_delete_and_a_deleted_database_takes_no_plan()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        await CreateAsync(client, key, project, "shop");
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel)).StatusCode);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/shop/migrations", admin, project, new { operations = new[] { CreateTable("orders") } }), Cancel),
            HttpStatusCode.NotFound, "db.database_not_found");
    }

    // covers: AC-11
    [Theory]
    [InlineData("GET", "/v1/db/shop/orders", null)]
    [InlineData("POST", "/v1/db/shop/orders", """{"total":1}""")]
    [InlineData("POST", "/v1/db/shop/transactions", """{"steps":[{"op":"create","table":"orders","data":{"total":1}}]}""")]
    [InlineData("POST", "/v1/db/shop/sql", """{"sql":"SELECT * FROM orders"}""")]
    public async Task A_request_whose_database_is_dropped_under_it_answers_not_found(string method, string path, string? body)
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        var shop = DatabaseId.Parse(await CreateAsync(client, key, project, "shop"), null);
        var projectId = ProjectId.Parse(project, null);
        var schema = ProjectSchema.SchemaName(projectId, shop);
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"), AddColumn("orders", "total", "integer"));

        // Stands in for the delete: it holds the table while the request, past its schema read, waits for it, then drops
        // the schema and the database's rows in one commit.
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var drop = await connection.BeginTransactionAsync(Cancel);
        await RunAsync($"LOCK TABLE \"{schema}\".\"orders\" IN ACCESS EXCLUSIVE MODE");
        var request = path.EndsWith("/sql", StringComparison.Ordinal) ? InProject(new HttpMethod(method), path, admin, project) : WithUser(new HttpMethod(method), path, key, project);
        request.Content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var answer = client.SendAsync(request, Cancel);
        for (var i = 0; await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = $1::regclass", Cancel, $"\"{schema}\".\"orders\"") == 0; i++)
        {
            Assert.True(i < 200 && !answer.IsCompleted, "The request never waited for the table.");
            await Task.Delay(50, Cancel);
        }

        await RunAsync($"DROP SCHEMA \"{schema}\" CASCADE");
        foreach (var table in (string[])["migrations", "schemas"])
        {
            await RunAsync($"DELETE FROM db_meta.{table} WHERE database_id = '{shop.Value}'");
        }

        await RunAsync($"DELETE FROM db_meta.databases WHERE id = '{shop.Value}'");
        await drop.CommitAsync(Cancel);

        await ProblemAsync(await answer, HttpStatusCode.NotFound, "db.database_not_found");

        async Task RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, drop);
            await command.ExecuteNonQueryAsync(Cancel);
        }
    }

    // covers: AC-11
    [Theory]
    [InlineData("GET", "orders")]
    [InlineData("POST", "orders")]
    [InlineData("POST", "transactions")]
    [InlineData("GET", "schema")]
    [InlineData("GET", "schema/stats")]
    [InlineData("GET", "tables/orders")]
    [InlineData("GET", "types?lang=ts")]
    [InlineData("GET", "migrations")]
    [InlineData("GET", "migrations/{id}")]
    [InlineData("POST", "migrations")]
    [InlineData("POST", "migrations/{id}/apply")]
    [InlineData("DELETE", "migrations/{id}")]
    public async Task A_request_whose_database_is_deleted_before_it_reads_the_schema_answers_not_found(string method, string path)
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);
        var shop = DatabaseId.Parse(await CreateAsync(client, key, project, "shop"), null);
        var schema = ProjectSchema.SchemaName(ProjectId.Parse(project, null), shop);
        await MigrateInAsync(client, admin, project, "shop", CreateTable("orders"), AddColumn("orders", "total", "integer"));
        var planned = (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/shop/migrations", admin, project, new { operations = new[] { CreateTable("items") } }), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString();

        // Stands in for the delete: it holds the database's row, its schema document and its migrations while the request,
        // past the lookup of the name, waits for one of them, then removes them all in one commit.
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var drop = await connection.BeginTransactionAsync(Cancel);
        await RunAsync($"SELECT 1 FROM db_meta.databases WHERE id = '{shop.Value}' FOR UPDATE");
        await RunAsync("LOCK TABLE db_meta.schemas, db_meta.migrations IN ACCESS EXCLUSIVE MODE");
        object? body = (method, path) switch
        {
            ("POST", "orders") => new { total = 1 },
            ("POST", "transactions") => new { steps = new[] { new { op = "create", table = "orders", data = new { total = 1 } } } },
            ("POST", "migrations") => new { operations = new[] { CreateTable("other") } },
            ("POST", _) => new { },
            _ => null,
        };
        var url = $"/v1/db/shop/{path.Replace("{id}", planned, StringComparison.Ordinal)}";
        var answer = client.SendAsync(
            path is "orders" or "transactions" ? WithUser(new HttpMethod(method), url, key, project, body) : InProject(new HttpMethod(method), url, admin, project, body), Cancel);
        for (var i = 0; await ScalarAsync<long>(owner,
            "SELECT count(*) FROM pg_locks WHERE NOT granted AND (locktype = 'transactionid' OR relation IN ('db_meta.schemas'::regclass, 'db_meta.migrations'::regclass))", Cancel) == 0; i++)
        {
            Assert.True(i < 200 && !answer.IsCompleted, "The request never waited for the delete.");
            await Task.Delay(50, Cancel);
        }

        await RunAsync($"DROP SCHEMA \"{schema}\" CASCADE");
        foreach (var table in (string[])["migrations", "schemas"])
        {
            await RunAsync($"DELETE FROM db_meta.{table} WHERE database_id = '{shop.Value}'");
        }

        await RunAsync($"DELETE FROM db_meta.databases WHERE id = '{shop.Value}'");
        await drop.CommitAsync(Cancel);

        await ProblemAsync(await answer, HttpStatusCode.NotFound, "db.database_not_found");

        async Task RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, drop);
            await command.ExecuteNonQueryAsync(Cancel);
        }
    }

    private static async Task HoldingAsync(string owner, string sql, ProjectId project, DatabaseId database, Func<Task> body)
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var hold = new NpgsqlCommand(sql, connection, transaction))
        {
            hold.Parameters.AddWithValue(project.Value);
            hold.Parameters.AddWithValue(database.Value);
            Assert.NotNull(await hold.ExecuteScalarAsync(Cancel));
        }

        await body();
        await transaction.RollbackAsync(Cancel);
    }

    private static async Task<string> CreateAsync(HttpClient client, string key, string project, string name) =>
        (await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;

    private static async Task<string> AskAsync(HttpClient client, string agent, string database) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/databases/{database}/request_delete", agent, json: new { reason = "Old data." }), Cancel),
            HttpStatusCode.OK, Cancel)).GetProperty("pending_approval").GetProperty("id").GetString()!;

    private static async Task MigrateInAsync(HttpClient client, TestSession admin, string project, string database, params object[] operations)
    {
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations", admin, project, new { operations }), Cancel),
            HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
    }
}
