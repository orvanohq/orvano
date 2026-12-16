using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0032: a user creates rows through the Rows API, a guest lists them under the rules, the owner changes them, each change with its event and audit row.</summary>
public sealed class RowsThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object PublicNotes = SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]);

    [Fact]
    public async Task A_user_creates_a_guest_lists_and_the_owner_updates_and_deletes()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, PublicNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        var response = await client.SendAsync(Rows(HttpMethod.Post, "notes", a.AccessToken, project, new { title = "hello" }), Cancel);
        var created = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal($"/v1/db/default/notes/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("hello", created.GetProperty("title").GetString());
        Assert.Equal(a.UserId, created.GetProperty("owner_id").GetString());
        Assert.Equal(["id", "created_at", "updated_at", "owner_id", "title"], created.EnumerateObject().Select(p => p.Name));

        // A guest reads under read: any, but may not create.
        var listed = await client.ListAsync(null, project, "notes");
        Assert.Equal(created.GetRawText(), Assert.Single(listed).GetRawText());
        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Post, "notes", null, project, new { title = "guest" }), Cancel), HttpStatusCode.Forbidden, "db.permission_denied");

        // Another user reads the row but may not change it; the owner may.
        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Patch, $"notes/{id}", b.AccessToken, project, new { title = "taken" }), Cancel), HttpStatusCode.Forbidden, "db.permission_denied");
        var updated = await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"notes/{id}?select=title", a.AccessToken, project, new { title = "hello!" }));
        Assert.Equal("""{"title":"hello!"}""", updated.GetRawText());
        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Delete, $"notes/{id}", b.AccessToken, project), Cancel), HttpStatusCode.Forbidden, "db.permission_denied");
        var deleted = await client.SendAsync(Rows(HttpMethod.Delete, $"notes/{id}", a.AccessToken, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Get, $"notes/{id}", a.AccessToken, project), Cancel), HttpStatusCode.NotFound, "db.row_not_found");

        Assert.Equal(["db.row.created user default.notes", "db.row.updated user default.notes", "db.row.deleted user default.notes"], await OutboxAsync(owner, project));
        Assert.Equal(["db.row.created user row", "db.row.updated user row", "db.row.deleted user row"], await AuditAsync(owner, project));
        var payload = Assert.Single(await PayloadsAsync(owner, project, "db.row.created"));
        Assert.Equal("notes", payload.GetProperty("table").GetString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(created.GetRawText()), JsonNode.Parse(payload.GetProperty("row").GetRawText())));
        var change = Assert.Single(await PayloadsAsync(owner, project, "db.row.updated"));
        Assert.Equal(["title"], change.GetProperty("changed").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(a.UserId, change.GetProperty("old_owner_id").GetString());
    }

    [Fact]
    public async Task A_guest_creates_as_the_anonymous_actor_where_the_rules_allow_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["any"]));

        var created = await client.InsertAsync(null, project, "notes", new { title = "from a guest" });
        Assert.Equal(JsonValueKind.Null, created.GetProperty("owner_id").ValueKind);

        Assert.Equal(["db.row.created anonymous default.notes"], await OutboxAsync(owner, project));
        Assert.Equal(["db.row.created anonymous row"], await AuditAsync(owner, project));
    }

    [Fact]
    public async Task A_table_the_caller_can_never_touch_looks_missing()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["users"], create: ["users"]));

        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Get, "notes", null, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");
        await ProblemAsync(await client.SendAsync(Rows(HttpMethod.Get, "nothing", key, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");
        Assert.Empty(await client.ListAsync(key, project, "notes"));
    }
}
