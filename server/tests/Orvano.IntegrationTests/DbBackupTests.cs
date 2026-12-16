using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Jobs;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Project backups and the rows restore (spec 0092, AC-10, AC-11 and AC-13) through the real endpoints and jobs, real
/// Postgres and the real <c>pg_dump</c> and <c>pg_restore</c>: a project backup lists with <c>schema_matches</c>, a dry run
/// stores nothing, the restore takes a safety backup and brings the rows back exactly, and a changed table refuses.
/// </summary>
public sealed class DbBackupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Kept = "kept-rows-3b91";
    private const string Later = "later-rows-77de";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_project_backup_restores_its_rows_after_a_safety_backup()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.InsertAsync(key, project, "notes", new { body = Kept });

        // The test owner login is no superuser, so it needs the grant the docs name (spec 0092, AC-13).
        await ExecuteAsync(postgres.SuperuserConnectionString,
            $"GRANT SET ON PARAMETER session_replication_role TO \"{new Npgsql.NpgsqlConnectionStringBuilder(owner).Username}\"", Cancel);

        // Back up now: a queued project backup, run by its job.
        var created = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal("project", created.GetProperty("kind").GetString());
        Assert.Equal("queued", created.GetProperty("status").GetString());
        var backupId = BackupId.Parse(created.GetProperty("id").GetString()!, null);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.Conflict, "backup.in_progress");
        await RunAsync<RunBackupJob, RunBackup>(host, new RunBackup(backupId));

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var listed = Assert.Single(list.GetProperty("data").EnumerateArray());
        Assert.Equal(backupId.ToString(), listed.GetProperty("id").GetString());
        Assert.True(listed.GetProperty("schema_matches").GetBoolean());
        Assert.True(listed.GetProperty("restorable").GetBoolean());

        // Rows change after the backup.
        await client.InsertAsync(key, project, "notes", new { body = Later });
        var schema = ProjectSchemaName(project);
        await ExecuteAsync(owner, $"DELETE FROM \"{schema}\".notes WHERE body = $1", Cancel, Kept);

        // The dry run answers the plan and stores nothing.
        var dry = InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var plan = (await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("result");
        Assert.Equal(["default.notes"], plan.GetProperty("replaced_tables").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.restores", Cancel));

        var restore = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project), Cancel),
            HttpStatusCode.Created, Cancel);
        var restoreId = RestoreId.Parse(restore.GetProperty("id").GetString()!, null);
        await RunAsync<RestoreProjectJob, RestoreProject>(host, new RestoreProject(restoreId));

        var done = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/restores/{restoreId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("tables").GetInt32());
        Assert.Equal(1L, done.GetProperty("rows").GetInt64());
        var safety = done.GetProperty("safety_backup_id").GetString()!;
        Assert.Equal([Kept], await ColumnAsync(owner, $"SELECT body FROM \"{schema}\".notes ORDER BY body", Cancel));
        Assert.Equal("pre_restore", await ScalarAsync<string>(owner, "SELECT kind FROM backups.runs WHERE id = $1", Cancel, BackupId.Parse(safety, null).Value));
        Assert.Equal(["db_restore.requested", "db_restore.started", "db_restore.succeeded"],
            await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE target_type = 'db_restore' ORDER BY occurred_at, id", Cancel));

        // The safety backup also holds the project, so it lists beside the first.
        var after = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, after.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task A_changed_table_refuses_the_restore_and_other_projects_see_nothing()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        var (project, _) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var created = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.Created, Cancel);
        var backupId = BackupId.Parse(created.GetProperty("id").GetString()!, null);
        await RunAsync<RunBackupJob, RunBackup>(host, new RunBackup(backupId));

        await client.MigrateAsync(admin, project, AddColumn("notes", "title", "text"));
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var listed = Assert.Single(list.GetProperty("data").EnumerateArray());
        Assert.False(listed.GetProperty("schema_matches").GetBoolean());
        Assert.False(listed.GetProperty("restorable").GetBoolean());
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project), Cancel),
            HttpStatusCode.Conflict, "db_backup.schema_changed");

        // Another project sees neither the backup nor a restore of this one.
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var empty = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/backups", admin, other), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, empty.GetProperty("data").GetArrayLength());
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/backups/{backupId}", admin, other), Cancel),
            HttpStatusCode.NotFound, "backup.not_found");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.restores", Cancel));
    }

    // Spec 0094, AC-21: a project backup holds every database; its restore brings back each one's rows, and a database
    // made after it changes the fingerprint.
    [Fact]
    public async Task A_project_backup_holds_every_database_and_a_new_database_refuses_its_restore()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await ExecuteAsync(postgres.SuperuserConnectionString,
            $"GRANT SET ON PARAMETER session_replication_role TO \"{new Npgsql.NpgsqlConnectionStringBuilder(owner).Username}\"", Cancel);
        await JsonAsync(await client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "shop" }), Cancel), HttpStatusCode.Created, Cancel);
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/shop/migrations", admin, project,
            new { operations = new[] { CreateTable("orders"), AddColumn("orders", "item", "text") } }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/shop/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
        await client.InsertAsync(key, project, "notes", new { body = Kept });
        await JsonAsync(await client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/db/shop/orders", key, project, new { item = Kept }), Cancel), HttpStatusCode.Created, Cancel);

        var created = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/backups", admin, project), Cancel), HttpStatusCode.Created, Cancel);
        var backupId = BackupId.Parse(created.GetProperty("id").GetString()!, null);
        await RunAsync<RunBackupJob, RunBackup>(host, new RunBackup(backupId));
        var shopSchema = Assert.Single(await ColumnAsync(owner,
            "SELECT schema_name FROM information_schema.schemata WHERE schema_name LIKE $1 AND schema_name <> $2", Cancel, ProjectSchemaName(project) + "_%", ProjectSchemaName(project)));

        // Both databases' rows change after the backup.
        await ExecuteAsync(owner, $"DELETE FROM \"{ProjectSchemaName(project)}\".notes", Cancel);
        await ExecuteAsync(owner, $"DELETE FROM \"{shopSchema}\".orders", Cancel);

        var dry = InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal(["default.notes", "shop.orders"], (await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("result").GetProperty("replaced_tables").EnumerateArray().Select(t => t.GetString()));
        var restore = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project), Cancel),
            HttpStatusCode.Created, Cancel);
        var restoreId = RestoreId.Parse(restore.GetProperty("id").GetString()!, null);
        await RunAsync<RestoreProjectJob, RestoreProject>(host, new RestoreProject(restoreId));
        var done = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/restores/{restoreId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(("succeeded", 2, 2L), (done.GetProperty("status").GetString(), done.GetProperty("tables").GetInt32(), done.GetProperty("rows").GetInt64()));
        Assert.Equal([Kept], await ColumnAsync(owner, $"SELECT body FROM \"{ProjectSchemaName(project)}\".notes", Cancel));
        Assert.Equal([Kept], await ColumnAsync(owner, $"SELECT item FROM \"{shopSchema}\".orders", Cancel));

        // A database made after the backup changes the fingerprint: the backup no longer restores.
        await JsonAsync(await client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "later" }), Cancel), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", admin, project), Cancel),
            HttpStatusCode.Conflict, "db_backup.schema_changed");
    }

    // covers: AC-10, AC-11
    [Fact]
    public async Task A_developer_and_an_agent_back_up_and_list_but_only_an_admin_person_restores()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        var project = await client.CreateProjectIdAsync(admin, "Roles", Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"], name: "Reader");

        // A developer backs up and lists.
        var mine = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/backups", developer, project), Cancel), HttpStatusCode.Created, Cancel);
        var backupId = BackupId.Parse(mine.GetProperty("id").GetString()!, null);
        await RunAsync<RunBackupJob, RunBackup>(host, new RunBackup(backupId));
        var listed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/backups", developer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1, listed.GetProperty("data").GetArrayLength());

        // An agent with database.write backs up, one with database.read only lists.
        var theirs = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/backups", agent), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal("agent_token", theirs.GetProperty("requested_by").GetProperty("type").GetString());
        await RunAsync<RunBackupJob, RunBackup>(host, new RunBackup(BackupId.Parse(theirs.GetProperty("id").GetString()!, null)));
        var seen = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/backups", reader), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, seen.GetProperty("data").GetArrayLength());
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/backups", reader), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        // The restore is for admin people only: a developer is below the role, an agent never reaches it.
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", developer, project), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", agent), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/backups/{backupId}/restore", agent, dryRun: true), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await using var mcp = await host.McpAsync(agent, Cancel);
        var tools = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).ToList();
        Assert.Contains("create_database_backup", tools);
        Assert.DoesNotContain(tools, t => t.Contains("restore", StringComparison.Ordinal));
    }

    private static string ProjectSchemaName(string project) =>
        Orvano.Infrastructure.Database.ProjectSchema.SchemaName(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)));

    private static async Task RunAsync<TJob, TPayload>(OrvanoAppFactory host, TPayload payload)
        where TJob : IJobHandler<TPayload>
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var job = ActivatorUtilities.CreateInstance<TJob>(scope.ServiceProvider);
        await job.HandleAsync(new JobContext<TPayload>(JobId.New(), payload, 1, null, null, DateTimeOffset.UtcNow), Cancel);
    }
}
