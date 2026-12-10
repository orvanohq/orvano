using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The rules themselves over HTTP: shape, schema errors, rename and drop, ownership under rules (spec 0030, AC-2, AC-3, AC-5).</summary>
public sealed class PermissionRulesTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-2
    [Fact]
    public async Task Malformed_rules_are_refused_with_every_field_at_once()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Notes", Cancel);

        var problem = await ProblemAsync(await client.PlanAsync(admin, project,
        [
            CreateTable("notes"),
            SetRules("notes", read: ["any", "Everyone", "any", "label:a'b", "label:x;y"], update: [.. Enumerable.Repeat("owner", 51)]),
            new { type = "set_rules", table = "notes", rules = new { } },
            new { type = "create_table", table = "other", rules = new { read = L("any") } },
        ]), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(
        [
            ("operations[1].rules.read[1]", "invalid_value"),
            ("operations[1].rules.read[2]", "duplicate"),
            ("operations[1].rules.read[3]", "invalid_value"),
            ("operations[1].rules.read[4]", "invalid_value"),
            ("operations[1].rules.update", "too_long"),
            ("operations[2].rules", "required"),
            ("operations[3].rules", "invalid"),
        ], problem.GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString())));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations", Cancel));
    }

    // covers: AC-3
    [Fact]
    public async Task Schema_errors_name_the_operation_and_a_table_made_in_the_same_migration_takes_rules()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Notes", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), SetRules("notes", read: ["owner"]));
        // orvano_console_read is the SQL console's policy (spec 0039), not one of the rules.
        Assert.Equal(["orvano_console_read", "orvano_read"], await ColumnAsync(owner, "SELECT policyname FROM pg_policies WHERE schemaname = $1 ORDER BY policyname", Cancel, project));

        Assert.Equal(("operations[0].table", "table_not_found"), await SchemaErrorAsync(client, admin, project, SetRules("nope", read: ["any"])));
        Assert.Equal(("operations[0]", "no_change"), await SchemaErrorAsync(client, admin, project, SetRules("notes", read: ["owner"])));
        Assert.Equal(("operations[0].rules.update", "needs_read"), await SchemaErrorAsync(client, admin, project, SetRules("notes", read: [], update: ["owner"])));
        Assert.Equal(("operations[1].table", "table_not_found"), await SchemaErrorAsync(client, admin, project, Op("drop_table", "notes"), SetRules("notes", read: ["any"])));
    }

    // covers: AC-3 (rename and drop)
    [Fact]
    public async Task Rename_keeps_the_policies_and_drop_takes_them()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["guests"]));

        await client.MigrateAsync(admin, project, Op("rename_table", "notes", new { new_name = "memos" }));
        Assert.Equal(["memos orvano_console_read", "memos orvano_create", "memos orvano_read"],
            await ColumnAsync(owner, "SELECT tablename || ' ' || policyname FROM pg_policies WHERE schemaname = $1 ORDER BY policyname", Cancel, project));
        await client.CreatedRowAsync(null, project, "still open", table: "memos");
        Assert.Equal(["still open"], await client.TitlesAsync(null, project, "memos"));
        var table = Assert.Single((await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray());
        Assert.Equal(["any"], table.GetProperty("rules").GetProperty("read").EnumerateArray().Select(e => e.GetString()));

        await client.MigrateAsync(admin, project, Op("drop_table", "memos"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_policies WHERE schemaname = $1", Cancel, project));
        await client.MigrateAsync(admin, project, CreateTable("memos"), AddColumn("memos", "title", "text"));
        await AsRoleAsync(host, project, "owner", "INSERT INTO memos (title) VALUES ('hidden')");
        Assert.Empty(await client.TitlesAsync(null, project, "memos"));
        Assert.Equal(["hidden"], await client.TitlesAsync(key, project, "memos"));
        var fresh = Assert.Single((await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray());
        Assert.Equal("""{"read":[],"create":[],"update":[],"delete":[]}""", fresh.GetProperty("rules").GetRawText());
    }

    // covers: AC-5
    [Fact]
    public async Task Under_rules_owner_id_is_set_on_create_only_and_never_changed()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin,
            SetRules("notes", read: ["owner", "label:admin"], create: ["owner"], update: ["owner", "label:admin"], delete: ["owner"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await client.UpdateUserAsync(key, project, b.UserId, new { labels = L("admin") }, Cancel);

        // create: ["owner"] lets a user create rows they own, never rows of no one or of someone else.
        var a1 = await client.CreatedRowAsync(a.AccessToken, project, "a1", Uuid(a.UserId));
        await ProblemAsync(await client.SendAsync(CreateRow(a.AccessToken, project, "orphan"), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");
        await ProblemAsync(await client.SendAsync(CreateRow(a.AccessToken, project, "planted", Uuid(b.UserId)), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");

        // An admin labelled user edits someone else's row, but cannot take it or give it away.
        Assert.Equal(1, await client.CountAsync(UpdateRow(b.AccessToken, project, a1, new { title = "edited by b" })));
        await ProblemAsync(await client.SendAsync(UpdateRow(b.AccessToken, project, a1, new { owner_id = Uuid(b.UserId) }), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");
        await ProblemAsync(await client.SendAsync(UpdateRow(a.AccessToken, project, a1, new { owner_id = (string?)null }), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");

        // Delete needs read and the delete rule: b reads the row but may not delete it.
        Assert.Equal(0, await client.CountAsync(DeleteRow(b.AccessToken, project, a1)));

        // The owner role may move rows.
        Assert.Equal(1, await client.CountAsync(UpdateRow(key, project, a1, new { owner_id = Uuid(b.UserId) })));
        Assert.Empty(await client.TitlesAsync(a.AccessToken, project));
        Assert.Equal(["edited by b"], await client.TitlesAsync(b.AccessToken, project));
    }

    // covers: AC-3 (a document from before this feature)
    [Fact]
    public async Task A_schema_document_without_rules_reads_as_empty_and_takes_rules()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Notes", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "title", "text"));
        await ScalarAsync<object>(owner, """
            UPDATE db_meta.schemas
            SET document = json_build_object('tables', (SELECT json_agg((t::jsonb - 'rules')::json) FROM json_array_elements(document -> 'tables') t))
            """, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.schemas WHERE document::text LIKE '%rules%'", Cancel));

        var table = Assert.Single((await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray());
        Assert.Equal("""{"read":[],"create":[],"update":[],"delete":[]}""", table.GetProperty("rules").GetRawText());
        Assert.Equal(("operations[0]", "no_change"), await SchemaErrorAsync(client, admin, project, SetRules("notes", read: [])));

        await client.MigrateAsync(admin, project, SetRules("notes", read: ["any"]));
        Assert.Equal(["any"], (await client.SchemaAsync(admin, project)).GetProperty("tables")[0].GetProperty("rules").GetProperty("read").EnumerateArray().Select(e => e.GetString()));
    }

    private static async Task<(string?, string?)> SchemaErrorAsync(HttpClient client, TestSession admin, string project, params object[] operations)
    {
        var problem = await ProblemAsync(await client.PlanAsync(admin, project, operations), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        return (error.GetProperty("field").GetString(), error.GetProperty("code").GetString());
    }
}
