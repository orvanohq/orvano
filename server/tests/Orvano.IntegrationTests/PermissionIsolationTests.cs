using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The adversarial suite of spec 0030: labels and users react at once, fail closed, dry runs and limits (AC-9, AC-11, AC-14, AC-15).</summary>
public sealed class PermissionIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-11
    [Fact]
    public async Task A_label_change_counts_on_the_next_request_whatever_the_token_says()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["label:pro"]));
        await client.CreatedRowAsync(key, project, "premium");
        var user = await client.SignedInUserAsync(key, project, Cancel);

        Assert.Empty(await client.TitlesAsync(user.AccessToken, project));

        await JsonAsync(await client.UpdateUserAsync(key, project, user.UserId, new { labels = L("pro") }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["premium"], await client.TitlesAsync(user.AccessToken, project));

        // A refreshed token says pro; after the label goes, it still reads nothing.
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        var proToken = refreshed.GetProperty("access_token").GetString()!;
        Assert.Equal(["pro"], UserAdminTests.TokenLabels(proToken));
        await JsonAsync(await client.UpdateUserAsync(key, project, user.UserId, new { labels = Array.Empty<string>() }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(await client.TitlesAsync(proToken, project));
    }

    // covers: AC-11 (user:)
    [Fact]
    public async Task A_user_rule_opens_rows_to_that_user_and_no_other()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Setup");
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await client.MigrateAsync(admin, project, SetRules("notes", read: [$"user:{a.UserId}"], update: [$"user:{a.UserId}"]));
        var row = await client.CreatedRowAsync(key, project, "for a");

        Assert.Equal(["for a"], await client.TitlesAsync(a.AccessToken, project));
        Assert.Empty(await client.TitlesAsync(b.AccessToken, project));
        Assert.Empty(await client.TitlesAsync(null, project));
        Assert.Equal(1, await client.CountAsync(UpdateRow(a.AccessToken, project, row, new { title = "seen by a" })));
        Assert.Equal(0, await client.CountAsync(UpdateRow(b.AccessToken, project, row, new { title = "taken" })));
    }

    // covers: AC-15 (a table with no rules)
    [Fact]
    public async Task A_table_without_rules_answers_nothing_to_anyone_under_rules()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Closed", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [Orvano.Wire.Api.ApiScopes.AuthRead, Orvano.Wire.Api.ApiScopes.AuthWrite, Orvano.Wire.Api.ApiScopes.DatabaseRead, Orvano.Wire.Api.ApiScopes.DatabaseWrite]);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "title", "text"));
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var row = await client.CreatedRowAsync(key, project, "secret", Uuid(user.UserId));

        foreach (var bearer in new[] { null, user.AccessToken })
        {
            Assert.Empty(await client.TitlesAsync(bearer, project));
            Assert.Equal(0, await client.CountAsync(UpdateRow(bearer, project, row, new { title = "x" })));
            Assert.Equal(0, await client.CountAsync(DeleteRow(bearer, project, row)));
            await ProblemAsync(await client.SendAsync(CreateRow(bearer, project, "x"), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");
        }

        Assert.Equal(["secret"], await client.TitlesAsync(key, project));
    }

    // covers: AC-15 (claims are local to one transaction)
    [Fact]
    public async Task Claims_never_outlive_their_transaction_on_a_pooled_connection()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Pool", Cancel);
        var projectId = ProjectId.Parse(project, null);
        var database = TenantDatabaseOf(host.Services);
        var user = new PermissionCaller(CallerKind.User, Guid.CreateVersion7(), ["pro"], false);
        var guest = CallerClaims.Of(new PermissionCaller(CallerKind.Guest, null, [], false));

        for (var i = 0; i < 4; i++)
        {
            // Commit, roll back, abort with an error, and commit again.
            await using var transaction = await database.BeginAsync(projectId, DatabaseId.DefaultOf(projectId), TenantAccess.Rules, CallerClaims.Of(user), Cancel);
            Assert.Equal(user.UserId.ToString(), await ScalarInAsync(transaction, "SELECT orvano_rls.uid()::text"));
            switch (i)
            {
                case 1:
                    await transaction.RollbackAsync(Cancel);
                    break;
                case 2:
                    await Assert.ThrowsAsync<PostgresException>(() => ScalarInAsync(transaction, "SELECT 1 / 0"));
                    break;
                default:
                    await transaction.CommitAsync(Cancel);
                    break;
            }

            await using var next = await database.BeginAsync(projectId, DatabaseId.DefaultOf(projectId), TenantAccess.Rules, guest, Cancel);
            Assert.Equal("""{"type": "guest"}""", await ScalarInAsync(next, "SELECT orvano_rls.claims()::text"));
            Assert.Null(await ScalarInAsync(next, "SELECT orvano_rls.uid()::text"));
            Assert.Equal("{}", await ScalarInAsync(next, "SELECT orvano_rls.labels()::text"));
            await next.CommitAsync(Cancel);
        }

        // Every idle connection the pool hands out now holds no claims.
        var pool = host.Services.GetRequiredService<NpgsqlDataSource>();
        var connections = new List<NpgsqlConnection>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                connections.Add(await pool.OpenConnectionAsync(Cancel));
            }

            foreach (var connection in connections)
            {
                await using var command = new NpgsqlCommand("SELECT coalesce(current_setting('orvano.claims', true), '')", connection);
                Assert.Equal("", await command.ExecuteScalarAsync(Cancel));
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    // covers: AC-6, AC-15 (malformed claims fail, never allow)
    [Fact]
    public async Task Malformed_claims_make_the_statement_fail()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner", "label:pro"]));
        await AsRoleAsync(host, project, "owner", "INSERT INTO notes (title) VALUES ('x')");
        var database = TenantDatabaseOf(host.Services);
        var projectId = ProjectId.Parse(project, null);

        foreach (var (claims, state) in new[] { ("[]", "22023"), ("\"text\"", "22023"), ("""{"uid":"nope"}""", "22P02"), ("""{"labels":"pro"}""", "22023") })
        {
            await using var transaction = await database.BeginAsync(projectId, DatabaseId.DefaultOf(projectId), TenantAccess.Rules, claims, Cancel);
            var error = await Assert.ThrowsAsync<PostgresException>(() => ScalarInAsync(transaction, "SELECT count(*)::text FROM notes"));
            Assert.Equal(state, error.SqlState);
        }
    }

    // covers: AC-15 (a set_config text default stays data)
    [Fact]
    public async Task A_default_that_looks_like_sql_is_stored_as_text_and_never_runs()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        const string Sneaky = "x'); SELECT set_config('orvano.claims', '{\"uid\":\"00000000-0000-0000-0000-000000000001\"}', false); --";
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["guests"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "note", "text", @default: Sneaky));

        await client.CreatedRowAsync(null, project, "guest row");
        Assert.Equal([Sneaky], await AsRoleAsync(host, project, "owner", "SELECT note FROM notes"));
        var caller = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes/caller", null, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("guest", caller.GetProperty("kind").GetString());
        Assert.Equal([null], await AsRoleAsync(host, project, "api", "SELECT orvano_rls.uid()::text"));
        Assert.Equal(["guest row"], await client.TitlesAsync(key, project));
    }

    // covers: AC-14
    [Fact]
    public async Task A_dry_run_apply_rolls_the_policies_back_and_big_rules_count_toward_the_cap()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Dry", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"));

        var plan = await client.PlannedAsync(admin, project, SetRules("notes", read: ["any"]));
        var dry = await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!, dryRun: true), HttpStatusCode.OK, Cancel);
        Assert.Equal("applied", dry.GetProperty("result").GetProperty("status").GetString());
        Assert.Contains(dry.GetProperty("effects").GetProperty("sql").EnumerateArray(), s => s.GetString()!.StartsWith("CREATE POLICY \"orvano_read\"", StringComparison.Ordinal));
        // Only the SQL console's own policy (spec 0039) is left: no rules policy survived the dry run.
        Assert.Equal(["orvano_console_read"], await ColumnAsync(owner, "SELECT policyname FROM pg_policies WHERE schemaname = $1", Cancel, project));
        Assert.Equal("""{"read":[],"create":[],"update":[],"delete":[]}""",
            (await client.SchemaAsync(admin, project)).GetProperty("tables")[0].GetProperty("rules").GetRawText());

        // A viewer may not plan rules.
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        await ProblemAsync(await client.PlanAsync(viewer, project, [SetRules("notes", read: ["any"])]), HttpStatusCode.Forbidden, "auth.role_required");

        // Fifty labels on every action, set back and forth, pass the 200,000 character cap.
        string[] many = [.. Enumerable.Range(0, 50).Select(i => $"label:a-rather-long-label-number-{i:00}")];
        string[] other = [.. Enumerable.Range(0, 50).Select(i => $"label:another-long-label-number-{i:00}")];
        var operations = Enumerable.Range(0, 12).Select(i => SetRules("notes", read: i % 2 == 0 ? many : other, create: i % 2 == 0 ? many : other,
            update: i % 2 == 0 ? many : other, delete: i % 2 == 0 ? many : other)).ToArray();
        var refused = await ProblemAsync(await client.PlanAsync(admin, project, operations), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal(("operations", "limit_reached"), (refused.GetProperty("errors")[0].GetProperty("field").GetString(), refused.GetProperty("errors")[0].GetProperty("code").GetString()));
    }

    // covers: AC-9 (cross project), AC-10
    [Fact]
    public async Task A_project_never_reaches_another_projects_rows_whatever_its_rules_say()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (first, firstKey) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Cross one");
        var (second, secondKey) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Cross two");
        await client.CreatedRowAsync(firstKey, first, "first only");
        await client.CreatedRowAsync(secondKey, second, "second only");

        // Arrange done: a guest in each project sees only that project's rows, though both tables are open to anyone.
        Assert.Equal(["first only"], await client.TitlesAsync(null, first));
        Assert.Equal(["second only"], await client.TitlesAsync(null, second));

        // A key of one project naming the other is refused before any SQL runs.
        await ProblemAsync(await client.SendAsync(ListRows(firstKey, second), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // Under the first project's roles, rules or bypass, the second project's table is out of reach.
        var database = TenantDatabaseOf(host.Services);
        foreach (var access in new[] { TenantAccess.Rules, TenantAccess.Bypass })
        {
            await using var transaction = await database.BeginAsync(ProjectId.Parse(first, null), DatabaseId.DefaultOf(ProjectId.Parse(first, null)), access, CallerClaims.Of(new PermissionCaller(CallerKind.Guest, null, [], false)), Cancel);
            var error = await Assert.ThrowsAsync<PostgresException>(() => ScalarInAsync(transaction, $"SELECT count(*)::text FROM \"{second}\".\"notes\""));
            Assert.Equal("42501", error.SqlState);
        }
    }

    private static async Task<string?> ScalarInAsync(TenantTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction);
        var value = await command.ExecuteScalarAsync(Cancel);
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
