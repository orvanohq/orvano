using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0030: rules set by a migration, compiled to policies, enforced per user over HTTP (AC-1, AC-4, AC-6, AC-7, AC-9).</summary>
public sealed class PermissionThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerNotes = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);

    [Fact]
    public async Task Two_users_see_and_change_only_their_own_rows()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        var a1 = await client.CreatedRowAsync(a.AccessToken, project, "a1", Uuid(a.UserId));
        await client.CreatedRowAsync(a.AccessToken, project, "a2", Uuid(a.UserId));
        var b1 = await client.CreatedRowAsync(b.AccessToken, project, "b1", Uuid(b.UserId));

        Assert.Equal(["a1", "a2"], await client.TitlesAsync(a.AccessToken, project));
        Assert.Equal(["b1"], await client.TitlesAsync(b.AccessToken, project));

        var byId = await JsonAsync(await client.SendAsync(GetRow(b.AccessToken, project, a1), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(byId.GetProperty("rows").EnumerateArray());
        Assert.Equal(0, await client.CountAsync(UpdateRow(b.AccessToken, project, a1, new { title = "taken" })));
        Assert.Equal(0, await client.CountAsync(DeleteRow(b.AccessToken, project, a1)));

        await ProblemAsync(await client.SendAsync(CreateRow(b.AccessToken, project, "planted", Uuid(a.UserId)), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");
        await ProblemAsync(await client.SendAsync(UpdateRow(b.AccessToken, project, b1, new { owner_id = Uuid(a.UserId) }), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");

        Assert.Equal(["a1", "a2"], await client.TitlesAsync(a.AccessToken, project));
        Assert.Equal(["b1"], await client.TitlesAsync(b.AccessToken, project));
        Assert.Equal(["a1", "a2", "b1"], await client.TitlesAsync(key, project));

        Assert.Equal(1, await client.CountAsync(UpdateRow(a.AccessToken, project, a1, new { title = "a1!" })));
        Assert.Equal(1, await client.CountAsync(DeleteRow(b.AccessToken, project, b1)));
        Assert.Equal(["a1!", "a2"], await client.TitlesAsync(key, project));
    }

    [Fact]
    public async Task Set_rules_stores_the_lists_and_makes_exactly_the_four_policies_and_the_guard()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Notes", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "title", "text"));

        var plan = await client.PlannedAsync(admin, project, SetRules("notes", read: ["label:pro", "owner", "any"], create: ["users"]));
        var operation = Assert.Single(plan.GetProperty("operations").EnumerateArray());
        Assert.Equal("""{"read":["any","owner","label:pro"],"create":["users"],"update":[],"delete":[]}""", operation.GetProperty("rules").GetRawText());
        Assert.Equal(JsonValueKind.Null, operation.GetProperty("column").ValueKind);
        var sql = plan.GetProperty("sql").EnumerateArray().Select(s => s.GetString()!).ToList();
        Assert.Equal($"DROP POLICY IF EXISTS \"orvano_read\" ON \"{project}\".\"notes\"", sql[0]);
        Assert.Contains(sql, s => s.StartsWith($"CREATE POLICY \"orvano_read\" ON \"{project}\".\"notes\" AS PERMISSIVE FOR SELECT TO \"{project}_api\" USING ((true) OR", StringComparison.Ordinal));
        Assert.Contains(sql, s => s.StartsWith("CREATE OR REPLACE TRIGGER \"orvano_owner_guard\" BEFORE UPDATE OF \"owner_id\"", StringComparison.Ordinal));
        Assert.DoesNotContain(sql, s => s.Contains("FORCE", StringComparison.Ordinal));

        await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.OK, Cancel);

        // orvano_console_read is the SQL console's policy (spec 0039), not one of the rules.
        Assert.Equal(["orvano_console_read SELECT", "orvano_create INSERT", "orvano_read SELECT"],
            await ColumnAsync(owner, "SELECT policyname || ' ' || cmd FROM pg_policies WHERE schemaname = $1 AND tablename = 'notes' ORDER BY policyname", Cancel, project));
        Assert.Equal(["orvano_owner_guard"], await ColumnAsync(owner, "SELECT tgname FROM pg_trigger WHERE tgrelid = format('%I.notes', $1::text)::regclass AND tgname LIKE 'orvano_owner%'", Cancel, project));

        var table = Assert.Single((await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray());
        Assert.Equal("""{"read":["any","owner","label:pro"],"create":["users"],"update":[],"delete":[]}""", table.GetProperty("rules").GetRawText());
    }

    [Fact]
    public async Task The_runtime_schema_belongs_to_the_owner_and_tenant_roles_cannot_change_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Notes", Cancel);

        var logins = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>();
        Assert.Equal(logins.OwnerUser, await ScalarAsync<string>(owner, "SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = 'orvano_rls'", Cancel));
        Assert.Equal(["bad_claims", "claims", "guard_owner", "labels", "uid"],
            await ColumnAsync(owner, "SELECT proname FROM pg_proc WHERE pronamespace = 'orvano_rls'::regnamespace AND NOT prosecdef ORDER BY proname", Cancel));

        Assert.Equal([null], await AsRoleAsync(host, project, "api", "SELECT orvano_rls.uid()::text"));
        await AssertPostgresErrorAsync("42501", () => AsRoleAsync(host, project, "api", "CREATE OR REPLACE FUNCTION orvano_rls.uid() RETURNS uuid LANGUAGE sql AS 'SELECT NULL::uuid'"));
        await AssertPostgresErrorAsync("42501", () => AsRoleAsync(host, project, "owner", "CREATE FUNCTION orvano_rls.extra() RETURNS int LANGUAGE sql AS 'SELECT 1'"));
    }
}
