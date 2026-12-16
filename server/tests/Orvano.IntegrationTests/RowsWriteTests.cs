using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0032: values by column type, the body walker, create, update and delete, relations and refusals (AC-2 to AC-7, AC-15, AC-16).</summary>
public sealed class RowsWriteTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Items =
    [
        CreateTable("items"),
        AddColumn("items", "title", "text", required: true),
        AddColumn("items", "n", "integer"),
        AddColumn("items", "price", "decimal", @default: "1.50"),
        AddColumn("items", "done", "boolean", required: true, @default: false),
        AddColumn("items", "at", "datetime"),
        AddColumn("items", "data", "json"),
        AddColumn("items", "kind", "enum", values: ["a", "b"]),
        AddColumn("items", "file", "file", bucket: "files"),
    ];

    /// <summary>A project with the bucket <c>files</c> (spec 0051: a file column names its bucket) and the table <c>items</c>.</summary>
    private static async Task<(string Project, string Key)> ItemsProjectAsync(HttpClient client, TestSession admin)
    {
        var (project, key) = await client.RowsProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "files" });
        await client.MigrateAsync(admin, project, Items);
        return (project, key);
    }

    // Spec 0038 amended the limit: a json value 32 levels deep is created, read back and listed (it used to answer 500 at 64).
    [Fact]
    public async Task A_json_value_at_the_depth_limit_round_trips_and_one_level_more_is_refused()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await ItemsProjectAsync(client, admin);
        static JsonElement Deep(int levels) =>
            JsonDocument.Parse(string.Concat(Enumerable.Repeat("{\"a\":", levels)) + "1" + new string('}', levels), new JsonDocumentOptions { MaxDepth = 128 }).RootElement;

        var created = await client.InsertAsync(key, project, "items", new Dictionary<string, object?> { ["title"] = "deep", ["data"] = Deep(32) });
        Assert.Equal(Deep(32).GetRawText(), created.GetProperty("data").GetRawText());
        Assert.Single(await client.ListAsync(key, project, "items"));
        Assert.Single(await PayloadsAsync(owner, project, "db.row.created"));

        var refused = await client.RowsProblemAsync(Rows(HttpMethod.Post, "items", key, project, new Dictionary<string, object?> { ["title"] = "deeper", ["data"] = Deep(33) }),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["body data invalid_value"], Errors(refused));
    }

    [Fact]
    public async Task Every_column_type_round_trips_in_its_wire_format()
    {
        // A fixed clock, so the file column's link is the same on the create and the read (spec 0051, AC-6).
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await ItemsProjectAsync(client, admin);
        var file = (await JsonAsync(await client.SendAsync(StorageTestSupport.Console(HttpMethod.Post, "/files/files", admin, project, content: StorageTestSupport.Form(StorageTestSupport.Png)), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;

        var created = await client.InsertAsync(key, project, "items", new Dictionary<string, object?>
        {
            ["title"] = "Lamp",
            ["n"] = 9007199254740993,
            ["price"] = "12.50",
            ["done"] = true,
            ["at"] = "2026-12-08T10:15:00.5+02:00",
            ["data"] = JsonDocument.Parse("""{"b":1,"a":[1,2]}""").RootElement,
            ["kind"] = "a",
            ["file"] = file,
        });
        Assert.Equal(9007199254740993, created.GetProperty("n").GetInt64());
        Assert.Equal("12.50", created.GetProperty("price").GetString());
        Assert.True(created.GetProperty("done").GetBoolean());
        Assert.Equal("2026-12-08T08:15:00.500000Z", created.GetProperty("at").GetString());
        Assert.Equal(2, created.GetProperty("data").GetProperty("a").GetArrayLength());
        Assert.Equal(file, created.GetProperty("file").GetProperty("id").GetString());
        Assert.StartsWith(OrvanoAppFactory.TestPublicUrl, created.GetProperty("file").GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("owner_id").ValueKind);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}Z$", created.GetProperty("created_at").GetString());
        Assert.Equal(created.GetProperty("created_at").GetString(), created.GetProperty("updated_at").GetString());

        var id = created.GetProperty("id").GetString()!;
        var read = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"items/{id}", key, project));
        Assert.Equal(created.GetRawText(), read.GetRawText());

        // Defaults fill the columns a create leaves out, as a read answers them.
        var plain = await client.InsertAsync(key, project, "items", new { title = "Plain", price = 3 });
        Assert.Equal("3", plain.GetProperty("price").GetString());
        Assert.False(plain.GetProperty("done").GetBoolean());
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("n").ValueKind);
        var defaulted = await client.InsertAsync(key, project, "items", new { title = "Defaulted" });
        Assert.Equal("1.50", defaulted.GetProperty("price").GetString());
        Assert.Equal(defaulted.GetRawText(), (await client.RowsJsonAsync(Rows(HttpMethod.Get, $"items/{defaulted.GetProperty("id").GetString()}", key, project))).GetRawText());

        // A key may set owner_id; a usr_ ID is checked for shape only.
        var owned = await client.InsertAsync(key, project, "items", new { title = "Owned", owner_id = "usr_01h455vb4pex5vsknk084sn02q" });
        Assert.Equal("usr_01h455vb4pex5vsknk084sn02q", owned.GetProperty("owner_id").GetString());
    }

    [Fact]
    public async Task A_bad_body_names_each_field_and_runs_no_sql()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await ItemsProjectAsync(client, admin);

        var problem = await client.RowsProblemAsync(Rows(HttpMethod.Post, "items", key, project, new Dictionary<string, object?>
        {
            ["title"] = 5,
            ["n"] = 1.5,
            ["price"] = "abc",
            ["at"] = "2026-12-08 10:15:00Z",
            ["kind"] = "c",
            ["file"] = "nope",
            ["data"] = null,
            ["id"] = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b",
        }), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(
            ["body at invalid_value", "body file invalid_value", "body id read_only", "body kind invalid_value", "body n invalid_value", "body price invalid_value", "body title invalid_type"],
            Errors(problem).Order(StringComparer.Ordinal));

        var unknown = await client.RowsProblemAsync(Rows(HttpMethod.Post, "items", key, project, new { titel = "x" }), HttpStatusCode.BadRequest, "request.unknown_field");
        Assert.Contains("'title'", unknown.GetProperty("hint").GetString(), StringComparison.Ordinal);

        Assert.Contains("body title required", Errors(await client.RowsProblemAsync(Rows(HttpMethod.Post, "items", key, project, new { n = 1 }), HttpStatusCode.BadRequest, "request.validation_failed")));
        Assert.Contains("body done required", Errors(await client.RowsProblemAsync(Rows(HttpMethod.Post, "items", key, project, new { title = "x", done = (bool?)null }), HttpStatusCode.BadRequest, "request.validation_failed")));
        Assert.Equal(["body body invalid_type"], Errors(await client.RowsProblemAsync(RawRows(HttpMethod.Post, "items", key, project, "[1]"), HttpStatusCode.BadRequest, "request.validation_failed")));
        await client.RowsProblemAsync(RawRows(HttpMethod.Post, "items", key, project, """{"title":"a","title":"b"}"""), HttpStatusCode.BadRequest, "request.invalid");
        Assert.Empty(await client.ListAsync(key, project, "items"));
    }

    [Fact]
    public async Task An_update_merges_and_always_writes()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await ItemsProjectAsync(client, admin);
        var created = await client.InsertAsync(key, project, "items", new { title = "Lamp", n = 1, kind = "a" });
        var id = created.GetProperty("id").GetString()!;

        var response = await client.SendAsync(Rows(HttpMethod.Patch, $"items/{id}", key, project, new { n = (int?)null, kind = "b" }), Cancel);
        var updated = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Null(response.Headers.Location);
        Assert.Equal("Lamp", updated.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("n").ValueKind);
        Assert.Equal("b", updated.GetProperty("kind").GetString());

        var same = await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"items/{id}", key, project, new { kind = "b" }));
        Assert.True(string.CompareOrdinal(same.GetProperty("updated_at").GetString(), updated.GetProperty("updated_at").GetString()) >= 0);
        Assert.Equal(created.GetProperty("created_at").GetString(), same.GetProperty("created_at").GetString());
        Assert.Equal(2, (await PayloadsAsync(owner, project, "db.row.updated")).Count);

        Assert.Equal(["body body required"], Errors(await client.RowsProblemAsync(Rows(HttpMethod.Patch, $"items/{id}", key, project, new { }), HttpStatusCode.BadRequest, "request.validation_failed")));
        Assert.Contains("body title required", Errors(await client.RowsProblemAsync(Rows(HttpMethod.Patch, $"items/{id}", key, project, new { title = (string?)null }), HttpStatusCode.BadRequest, "request.validation_failed")));
        await client.RowsProblemAsync(Rows(HttpMethod.Patch, "items/0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b", key, project, new { n = 1 }), HttpStatusCode.NotFound, "db.row_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Patch, "items/not-a-uuid", key, project, new { n = 1 }), HttpStatusCode.NotFound, "db.row_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "items/not-a-uuid", key, project), HttpStatusCode.NotFound, "db.row_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Delete, "items/0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b", key, project), HttpStatusCode.NotFound, "db.row_not_found");
    }

    [Fact]
    public async Task Relations_are_checked_and_refusals_name_no_value()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
            CreateTable("authors"), AddColumn("authors", "name", "text", unique: true),
            CreateTable("posts"), AddColumn("posts", "title", "text"), AddColumn("posts", "author_id", "relation", references: "authors", onDelete: "restrict"),
            CreateTable("likes"), AddColumn("likes", "post_id", "relation", references: "posts", onDelete: "cascade"));

        var author = (await client.InsertAsync(key, project, "authors", new { name = "Ada" })).GetProperty("id").GetString()!;
        var post = (await client.InsertAsync(key, project, "posts", new { title = "Hi", author_id = author.ToUpperInvariant() })).GetProperty("id").GetString()!;
        await client.InsertAsync(key, project, "likes", new { post_id = post });

        var missing = await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", key, project, new { author_id = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b" }), (HttpStatusCode)422, "db.relation_not_found");
        Assert.Equal(["body author_id not_found"], Errors(missing));

        var duplicate = await client.RowsProblemAsync(Rows(HttpMethod.Post, "authors", key, project, new { name = "Ada" }), HttpStatusCode.Conflict, "db.unique_violation");
        Assert.DoesNotContain("Ada", duplicate.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("name", duplicate.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var referenced = await client.RowsProblemAsync(Rows(HttpMethod.Delete, $"authors/{author}", key, project), HttpStatusCode.Conflict, "db.row_referenced");
        Assert.Contains("posts", referenced.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("author_id", referenced.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A cascade runs as Postgres runs it.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{post}", key, project), Cancel)).StatusCode);
        Assert.Empty(await client.ListAsync(key, project, "likes"));
    }

    [Fact]
    public async Task Under_rules_owner_id_is_the_caller_and_a_hidden_parent_looks_missing()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
            CreateTable("lists"), AddColumn("lists", "name", "text"),
            SetRules("lists", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]),
            CreateTable("todos"), AddColumn("todos", "list_id", "relation", references: "lists"),
            SetRules("todos", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        await client.RowsProblemAsync(Rows(HttpMethod.Post, "lists", a.AccessToken, project, new { name = "x", owner_id = b.UserId }), HttpStatusCode.BadRequest, "request.validation_failed");
        var list = await client.InsertAsync(a.AccessToken, project, "lists", new { name = "Mine" });
        Assert.Equal(a.UserId, list.GetProperty("owner_id").GetString());
        var listId = list.GetProperty("id").GetString()!;

        var hidden = await client.RowsProblemAsync(Rows(HttpMethod.Post, "todos", b.AccessToken, project, new { list_id = listId }), (HttpStatusCode)422, "db.relation_not_found");
        var absent = await client.RowsProblemAsync(Rows(HttpMethod.Post, "todos", b.AccessToken, project, new { list_id = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b" }), (HttpStatusCode)422, "db.relation_not_found");
        Assert.Equal(Errors(absent), Errors(hidden));
        Assert.Equal(absent.GetProperty("detail").GetString(), hidden.GetProperty("detail").GetString());

        // B cannot tell A's row from a missing one.
        await client.RowsProblemAsync(Rows(HttpMethod.Get, $"lists/{listId}", b.AccessToken, project), HttpStatusCode.NotFound, "db.row_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Patch, $"lists/{listId}", b.AccessToken, project, new { name = "taken" }), HttpStatusCode.NotFound, "db.row_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Delete, $"lists/{listId}", b.AccessToken, project), HttpStatusCode.NotFound, "db.row_not_found");
        Assert.Equal("Mine", (await client.RowsJsonAsync(Rows(HttpMethod.Get, $"lists/{listId}", a.AccessToken, project))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_create_the_caller_cannot_read_answers_only_the_id()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["users"], create: ["any"]));

        var response = await client.SendAsync(Rows(HttpMethod.Post, "notes", null, project, new { title = "drop box" }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = Assert.Single(body.EnumerateObject()).Value.GetString();
        Assert.Equal($"/v1/db/default/notes/{id}", response.Headers.Location?.OriginalString);
    }
}
