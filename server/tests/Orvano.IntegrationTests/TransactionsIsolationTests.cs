using System.Net;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TransactionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0038, adversarial: under rules a transaction can do nothing its steps could not do one by one, and hostile text never reaches SQL (AC-11, security model).</summary>
public sealed class TransactionsIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Missing = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Tables =
    [
        .. Table("notes", ("title", "text")), SetRules("notes", read: ["any"], create: ["any"], update: ["owner"], delete: ["owner"]),
        .. Table("vault", ("title", "text")), SetRules("vault", read: ["users"], create: ["users"], update: ["users"], delete: ["users"]),
        .. Table("parents", ("name", "text")), SetRules("parents", read: ["users"], create: ["any"]),
        CreateTable("children"), AddColumn("children", "parent_id", "relation", references: "parents"), SetRules("children", read: ["any"], create: ["any"]),
    ];

    // covers: AC-11
    [Fact]
    public async Task An_agent_without_admin_changes_no_row_an_owner_rule_keeps_from_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Tables);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var mine = (await client.InsertAsync(user.AccessToken, project, "notes", new { title = "mine" })).GetProperty("id").GetString()!;
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        object[][] attempts =
        [
            [new { op = "update", table = "notes", row_id = mine, data = new { title = "taken" } }],
            [new { op = "update", table = "notes", row_id = mine, data = new { title = "taken" }, filter = "title.eq.mine" }],
            [new { op = "delete", table = "notes", row_id = mine }],
            [new { op = "delete", table = "notes", row_id = mine, filter = "title.eq.mine" }],
            [new { op = "create", table = "notes", @ref = "n", data = new { title = "agent" } }, new { op = "update", table = "notes", row_ref = "n", data = new { title = "x" } }],
            [new { op = "create", table = "notes", @ref = "n", data = new { title = "agent" } }, new { op = "delete", table = "notes", row_ref = "n" }],
        ];
        foreach (var steps in attempts)
        {
            await client.TxProblemAsync(agent, project, HttpStatusCode.Forbidden, "db.permission_denied", steps);
        }

        var notes = await client.ListAsync(key, project, "notes");
        Assert.Equal("mine", Assert.Single(notes).GetProperty("title").GetString());
        Assert.Equal(user.UserId, notes[0].GetProperty("owner_id").GetString());
        Assert.Equal(["db.row.created user default.notes"], await OutboxAsync(owner, project));
    }

    // covers: AC-5, AC-11
    [Fact]
    public async Task A_closed_table_looks_missing_before_any_impossible_write_and_leaks_nothing()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Tables);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var vault = (await client.InsertAsync(key, project, "vault", new { title = "secret" })).GetProperty("id").GetString()!;

        var closed = await client.TxProblemAsync(agent, project, HttpStatusCode.NotFound, "db.table_not_found",
            new { op = "update", table = "notes", row_id = Missing, data = new { title = "x" } },
            new { op = "delete", table = "vault", row_id = vault });
        Assert.Equal(["body steps[1].table not_found"], Errors(closed));
        var nothing = await client.TxProblemAsync(agent, project, HttpStatusCode.NotFound, "db.table_not_found",
            new { op = "delete", table = "nowhere", row_id = vault });
        Assert.Equal(closed.GetProperty("detail").GetString()!.Replace("Step 1 (delete vault)", "Step 0 (delete nowhere)", StringComparison.Ordinal),
            nothing.GetProperty("detail").GetString());
        Assert.Equal(nothing.GetProperty("hint").GetRawText(), closed.GetProperty("hint").GetRawText());
        await client.TxProblemAsync(agent, project, HttpStatusCode.Forbidden, "db.permission_denied",
            new { op = "update", table = "notes", row_id = Missing, data = new { title = "x" } });
        Assert.Single(await client.ListAsync(key, project, "vault"));
    }

    // covers: AC-6, AC-11
    [Fact]
    public async Task A_relation_reaches_only_rows_the_agent_reads_or_made_in_this_transaction()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Tables);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var hidden = (await client.InsertAsync(key, project, "parents", new { name = "hidden" })).GetProperty("id").GetString()!;

        var refused = await client.TxProblemAsync(agent, project, (HttpStatusCode)422, "db.relation_not_found",
            new { op = "create", table = "children", data = new { parent_id = hidden } });
        Assert.Equal(["body steps[0].data.parent_id not_found"], Errors(refused));

        // A parent it may create but not read: the create answers only its ID, and a child may point at it.
        var results = await client.RunTxAsync(agent, project,
            new { op = "create", table = "parents", @ref = "p", data = new { name = "made" } },
            new { op = "create", table = "children", data = new Dictionary<string, object> { ["parent_id"] = Ref("p") } });
        var parent = results[0].GetProperty("row");
        Assert.Equal(["id"], parent.EnumerateObject().Select(p => p.Name));
        Assert.Equal(parent.GetProperty("id").GetString(), results[1].GetProperty("row").GetProperty("parent_id").GetString());
    }

    // covers: AC-4, AC-11
    [Fact]
    public async Task Hostile_text_in_every_field_stays_data()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Tables);
        var note = (await client.InsertAsync(key, project, "notes", new { title = "safe" })).GetProperty("id").GetString()!;
        const string Drop = "x\"); DROP TABLE notes; --";

        foreach (var table in new[] { Drop, new string('t', 300), "pg_catalog.pg_class", "notes ", "NOTES" })
        {
            var problem = await client.TxProblemAsync(key, project, HttpStatusCode.NotFound, "db.table_not_found", new { op = "delete", table, row_id = note });
            Assert.DoesNotContain(table.Trim(), problem.GetProperty("detail").GetString()!.Replace("notes", "", StringComparison.Ordinal), StringComparison.Ordinal);
        }

        await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "create", table = "notes", @ref = "x'; DROP TABLE notes; --", data = new { title = "x" } });
        await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "delete", table = "notes", row_ref = Drop });
        await client.TxProblemAsync(key, project, HttpStatusCode.Conflict, "db.condition_failed",
            new { op = "update", table = "notes", row_id = note, data = new { title = "y" }, filter = $"title.eq.\"{Drop.Replace("\"", "", StringComparison.Ordinal)}\"" });
        await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "update", table = "notes", row_id = note, data = new { title = "y" }, select = Drop });
        var unknown = await client.TxProblemAsync(key, project, HttpStatusCode.BadRequest, "request.unknown_field",
            new { op = "create", table = "notes", data = new Dictionary<string, object> { [Drop] = 1 } });
        Assert.Equal([$"body steps[0].data.{Drop} unknown_field"], Errors(unknown));

        var created = await client.RunTxAsync(key, project, new { op = "update", table = "notes", row_id = note, data = new { title = Drop } });
        Assert.Equal(Drop, created[0].GetProperty("row").GetProperty("title").GetString());
        Assert.Single(await client.ListAsync(key, project, "notes"));
    }
}
