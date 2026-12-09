using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0032: <c>select</c> with relation expansions (AC-14) and bulk insert (AC-8).</summary>
public sealed class RowsSelectTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Blog =
    [
        CreateTable("authors"), AddColumn("authors", "name", "text"),
        SetRules("authors", read: ["owner"], create: ["users"]),
        CreateTable("posts"), AddColumn("posts", "title", "text"), AddColumn("posts", "author_id", "relation", references: "authors"),
        AddColumn("posts", "editor", "relation", references: "authors"),
        SetRules("posts", read: ["any"], create: ["users"], update: ["owner"]),
    ];

    private static string Q(string value) => Uri.EscapeDataString(value);

    [Fact]
    public async Task Select_shapes_every_answer_and_expands_one_level_under_the_callers_rules()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Blog);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var author = (await client.InsertAsync(a.AccessToken, project, "authors", new { name = "Ada" })).GetProperty("id").GetString()!;

        var created = await client.RowsJsonAsync(Rows(HttpMethod.Post, "posts?select=" + Q("title,author_id(name),by:editor(id,name)"), a.AccessToken, project,
            new { title = "Hi", author_id = author, editor = author }), HttpStatusCode.Created);
        Assert.Equal("""{"title":"Hi","author":{"name":"Ada"},"by":{"id":"__ID__","name":"Ada"}}""".Replace("__ID__", author, StringComparison.Ordinal), created.GetRawText());

        var listedByA = Assert.Single(await client.ListAsync(a.AccessToken, project, "posts?select=" + Q("title,author:author_id(*)")));
        Assert.Equal(["id", "created_at", "updated_at", "owner_id", "name"], listedByA.GetProperty("author").EnumerateObject().Select(p => p.Name));

        // B reads the post but not A's author: the expansion is null, never the row.
        var listedByB = Assert.Single(await client.ListAsync(b.AccessToken, project, "posts?select=" + Q("*,author_id(name)")));
        Assert.Equal(JsonValueKind.Null, listedByB.GetProperty("author").ValueKind);
        Assert.Equal(author, listedByB.GetProperty("author_id").GetString());
        Assert.Equal(JsonValueKind.Null, Assert.Single(await client.ListAsync(null, project, "posts?select=" + Q("author_id(name)"))).GetProperty("author").ValueKind);

        var id = (await client.ListAsync(key, project, "posts?select=id"))[0].GetProperty("id").GetString()!;
        Assert.Equal("""{"title":"Hi"}""", (await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{id}?select=title", b.AccessToken, project))).GetRawText());
        var updated = await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"posts/{id}?select=" + Q("title,author_id(name)"), a.AccessToken, project, new { title = "Hello" }));
        Assert.Equal("""{"title":"Hello","author":{"name":"Ada"}}""", updated.GetRawText());

        async Task<List<string>> Bad(string select, string code = "request.validation_failed") =>
            Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, "posts?select=" + Q(select), key, project), HttpStatusCode.BadRequest, code));
        Assert.Equal(["query select invalid_value"], await Bad(""));
        Assert.Equal(["query select invalid_value"], await Bad("title,title"));
        Assert.Equal(["query select invalid_value"], await Bad("title(name)"));
        Assert.Equal(["query select invalid_value"], await Bad("editor(name)"));
        Assert.Equal(["query select invalid_value"], await Bad("author_id(name,x:editor(name))"));
        Assert.Equal(["query select too_long"], await Bad(string.Join(",", Enumerable.Range(0, 11).Select(i => $"k{i}:author_id(name)"))));
        Assert.Equal(["query select not_found"], await Bad("nope", "db.column_not_found"));
    }

    [Fact]
    public async Task A_bulk_insert_checks_every_row_first_then_inserts_all_or_none()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
            CreateTable("tags"), AddColumn("tags", "name", "text", required: true, unique: true), AddColumn("tags", "weight", "integer", @default: 1));

        var bad = await client.RowsProblemAsync(RawRows(HttpMethod.Post, "tags/bulk", key, project, """{"rows":[{"name":"a"},5,{"weight":"x"},{"name":"d","nope":1}]}"""),
            HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.Contains("body rows[3].nope unknown_field", Errors(bad));
        var invalid = await client.RowsProblemAsync(RawRows(HttpMethod.Post, "tags/bulk", key, project, """{"rows":[{"name":"a"},5,{"weight":"x"}]}"""),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["body rows[1] invalid_type", "body rows[2].name required", "body rows[2].weight invalid_type"], Errors(invalid).Order(StringComparer.Ordinal));
        Assert.Equal(["body rows too_short"], Errors(await client.RowsProblemAsync(RawRows(HttpMethod.Post, "tags/bulk", key, project, """{"rows":[]}"""), HttpStatusCode.BadRequest, "request.validation_failed")));
        var many = "{\"rows\":[" + string.Join(",", Enumerable.Range(0, 1001).Select(i => $"{{\"name\":\"t{i}\"}}")) + "]}";
        Assert.Equal(["body rows too_long"], Errors(await client.RowsProblemAsync(RawRows(HttpMethod.Post, "tags/bulk", key, project, many), HttpStatusCode.BadRequest, "request.validation_failed")));

        var duplicate = await client.RowsProblemAsync(Rows(HttpMethod.Post, "tags/bulk", key, project, new { rows = new object[] { new { name = "x" }, new { name = "x" } } }),
            HttpStatusCode.Conflict, "db.unique_violation");
        Assert.DoesNotContain("rows[", duplicate.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(await client.ListAsync(key, project, "tags"));

        var thousand = "{\"rows\":[" + string.Join(",", Enumerable.Range(0, 1000).Select(i => i % 2 == 0 ? $"{{\"name\":\"t{i}\"}}" : $"{{\"name\":\"t{i}\",\"weight\":{i}}}")) + "]}";
        var response = await client.SendAsync(RawRows(HttpMethod.Post, "tags/bulk?select=id,name,weight", key, project, thousand), Cancel);
        var result = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Null(response.Headers.Location);
        var data = result.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(1000, data.Count);
        Assert.Equal(Enumerable.Range(0, 1000).Select(i => $"t{i}"), data.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal(1, data[0].GetProperty("weight").GetInt64());
        Assert.Equal(999, data[999].GetProperty("weight").GetInt64());
        var ids = data.Select(r => r.GetProperty("id").GetString()!).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        Assert.Equal(1000, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "tags/count", key, project))).GetProperty("count").GetInt64());
        Assert.Equal(1000, (await PayloadsAsync(owner, project, "db.row.created")).Count);
        Assert.Equal(1000, (await AuditAsync(owner, project)).Count);
    }
}
