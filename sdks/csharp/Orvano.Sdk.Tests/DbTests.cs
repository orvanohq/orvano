using System.Text.Json.Nodes;
using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>Spec 0073, AC-9: <c>Db.From</c> on JSON rows, the filter encoding and the write rules.</summary>
public sealed class DbTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Rows = """{"data":[{"id":"row_1","title":"A"}],"next_cursor":null}""";

    [Fact]
    public async Task A_query_sends_its_filters_order_select_limit_and_cursor()
    {
        var handler = new FakeHandler().Json(200, Rows);
        using var server = Fakes.Server(handler);
        var page = await server.Db.From("posts")
            .Select(" id, title ,author(name) ")
            .Eq("title", "a \"quoted\" \\ title")
            .Gt("views", 10L)
            .Lte("created_at", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)))
            .In("status", "draft", "live")
            .Contains("body", "hi")
            .IsNull("deleted_at")
            .IsNull("published_at", false)
            .Neq("pinned", true)
            .OrderByDescending("views")
            .OrderBy("title")
            .Limit(20)
            .Cursor("cur_1")
            .PageAsync(Token);

        Assert.Equal("row_1", page.Data[0]["id"]!.GetValue<string>());
        var query = Uri.UnescapeDataString(handler.Seen[0].Uri.Query);
        Assert.Equal(
            "?filter=title.eq.\"a \\\"quoted\\\" \\\\ title\",views.gt.10,created_at.lte.\"2026-01-02T02:04:05.000000Z\",status.in.(\"draft\",\"live\"),body.contains.\"hi\",deleted_at.is_null.true,published_at.is_null.false,pinned.neq.true"
            + "&sort=-views,title&select=id,title,author(name)&limit=20&cursor=cur_1",
            query);
        Assert.Equal("/v1/db/default/posts", handler.Seen[0].Uri.AbsolutePath);
    }

    [Fact]
    public void Bad_filter_values_throw_before_sending()
    {
        using var server = Fakes.Server(new FakeHandler());
        var posts = server.Db.From("posts");
        Assert.Throws<ArgumentNullException>(() => posts.Eq("a", null!));
        Assert.Throws<ArgumentException>(() => posts.Eq("a", 1.5));
        Assert.Throws<ArgumentException>(() => posts.Eq("a", 1.5m));
        Assert.Throws<ArgumentException>(() => posts.In("a"));
        Assert.Throws<ArgumentException>(() => posts.Eq("", "x"));
    }

    [Fact]
    public void An_int_and_an_enum_struct_are_filter_values()
    {
        Assert.Equal("7", FilterEncoding.Encode(7));
        Assert.Equal("\"on.hold\"", FilterEncoding.Encode(Fixture.WidgetStatus.OnHold));
        Assert.Equal("(\"active\",\"retired\")", FilterEncoding.EncodeList([Fixture.WidgetStatus.Active, Fixture.WidgetStatus.Retired]));
    }

    [Fact]
    public void Every_step_answers_a_new_query()
    {
        using var server = Fakes.Server(new FakeHandler());
        var all = server.Db.From("posts");
        var some = all.Eq("a", 1);

        Assert.Equal("posts?", all.ToString());
        Assert.Equal("posts?filter=a.eq.1", some.ToString());
    }

    [Fact]
    public async Task A_write_on_a_narrowed_query_throws_before_sending()
    {
        var handler = new FakeHandler();
        using var server = Fakes.Server(handler);
        var narrowed = server.Db.From("posts").Eq("a", 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => narrowed.InsertAsync([], cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.From("posts").Limit(1).UpdateAsync("row_1", [], cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.From("posts").OrderBy("a").DeleteAsync("row_1", cancellationToken: Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.From("posts").Cursor("c").InsertIdAsync([], cancellationToken: Token));
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task Writes_send_the_row_and_answer_it()
    {
        var handler = new FakeHandler()
            .Json(201, """{"id":"row_1","title":"A"}""")
            .Json(201, """{"data":[{"id":"row_1"},{"id":"row_2"}]}""")
            .Json(201, """{"id":"row_3"}""")
            .Json(200, """{"id":"row_1","title":"B"}""")
            .Empty(204);
        using var server = Fakes.Server(handler);
        var posts = server.Db.From("posts");

        var created = await posts.InsertAsync(new JsonObject { ["title"] = "A" }, cancellationToken: Token);
        var many = await posts.Select("id").InsertManyAsync([new JsonObject { ["title"] = "A" }, new JsonObject { ["title"] = "B" }], cancellationToken: Token);
        var id = await posts.InsertIdAsync(new JsonObject { ["title"] = "C" }, cancellationToken: Token);
        var updated = await posts.UpdateAsync("row_1", new JsonObject { ["title"] = "B" }, cancellationToken: Token);
        await posts.DeleteAsync("row_1", cancellationToken: Token);

        Assert.Equal("A", created["title"]!.GetValue<string>());
        Assert.Equal(2, many.Count);
        Assert.Equal("row_3", id);
        Assert.Equal("B", updated["title"]!.GetValue<string>());
        Assert.Equal("""{"title":"A"}""", handler.Seen[0].Text);
        Assert.Equal("""{"rows":[{"title":"A"},{"title":"B"}]}""", handler.Seen[1].Text);
        Assert.Contains("select=id", handler.Seen[2].Uri.Query, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Patch, handler.Seen[3].Method);
        Assert.Equal("/v1/db/default/posts/row_1", handler.Seen[4].Uri.AbsolutePath);
        Assert.NotNull(handler.Seen[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task A_hidden_create_throws_with_the_ids()
    {
        var handler = new FakeHandler().Json(201, """{"id":"row_1"}""").Json(201, """{"data":[{"id":"row_1","title":"A"},{"id":"row_2"}]}""");
        using var server = Fakes.Server(handler);

        var one = await Assert.ThrowsAsync<OrvanoRowHiddenException>(() => server.Db.From("posts").InsertAsync(new JsonObject { ["title"] = "A" }, cancellationToken: Token));
        Assert.Equal(["row_1"], one.Ids);
        var many = await Assert.ThrowsAsync<OrvanoRowHiddenException>(() => server.Db.From("posts").InsertManyAsync([[], []], cancellationToken: Token));
        Assert.Equal(["row_1", "row_2"], many.Ids);
        Assert.Equal(2, many.Results.Count);
    }

    [Fact]
    public async Task Find_answers_null_only_for_a_missing_row()
    {
        var handler = new FakeHandler().Problem(404, "db.row_not_found").Problem(404, "db.table_not_found").Json(200, """{"id":"row_1"}""");
        using var server = Fakes.Server(handler);
        var posts = server.Db.From("posts");

        Assert.Null(await posts.FindAsync("row_9", Token));
        await Assert.ThrowsAsync<OrvanoApiException>(() => posts.FindAsync("row_9", Token));
        Assert.NotNull(await posts.FindAsync("row_1", Token));
    }

    [Fact]
    public async Task Count_sends_only_the_filter_and_ListAll_walks_from_the_cursor()
    {
        var handler = new FakeHandler()
            .Json(200, """{"count":42}""")
            .Json(200, """{"data":[{"id":"row_1"}],"next_cursor":"c2"}""")
            .Json(200, """{"data":[{"id":"row_2"}],"next_cursor":null}""");
        using var server = Fakes.Server(handler);
        var query = server.Db.From("posts").Eq("a", 1).OrderBy("a").Cursor("c1");

        Assert.Equal(42, await query.CountAsync(Token));
        Assert.Equal("?filter=a.eq.1", Uri.UnescapeDataString(handler.Seen[0].Uri.Query));
        var ids = new List<string>();
        await foreach (var row in query.ListAllAsync(Token))
        {
            ids.Add(row["id"]!.GetValue<string>());
        }

        Assert.Equal(["row_1", "row_2"], ids);
        Assert.Contains("cursor=c1", handler.Seen[1].Uri.Query, StringComparison.Ordinal);
        Assert.Contains("cursor=c2", handler.Seen[2].Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_link_reads_writes_and_never_prints_its_url()
    {
        var link = OrvanoFileLink.FromJson(new JsonObject { ["id"] = "fil_1", ["url"] = "https://x/secret-sig", ["expires_at"] = "2026-12-01T10:00:00.000000Z" });

        Assert.Equal("fil_1", link.Id);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), link.ExpiresAt);
        Assert.Equal("""{"id":"fil_1","url":"https://x/secret-sig","expires_at":"2026-12-01T10:00:00.000000Z"}""", link.ToJson().ToJsonString());
        Assert.DoesNotContain("secret-sig", link.ToString(), StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => OrvanoFileLink.FromJson(new JsonObject { ["id"] = 1 }));
    }

    // Spec 0094, AC-25: Db is the default database; Database(name) picks another one.
    [Fact]
    public async Task Database_queries_that_database_and_refuses_a_bad_name()
    {
        var handler = new FakeHandler().Json(200, Rows).Json(200, """{"count":2}""");
        using var server = Fakes.Server(handler);
        await server.Db.Database("analytics").From("events").Limit(5).PageAsync(Token);
        Assert.Equal("/v1/db/analytics/events", handler.Seen[0].Uri.AbsolutePath);
        Assert.Equal(2, await server.Db.Database("default").From("events").CountAsync(Token));
        Assert.Equal("/v1/db/default/events/count", handler.Seen[1].Uri.AbsolutePath);
        Assert.Equal("analytics", server.Db.Database("analytics").Name);
        Assert.Throws<ArgumentException>(() => server.Db.Database("Analytics"));
        Assert.Throws<ArgumentException>(() => server.Db.Database(new string('a', 33)));
        Assert.Throws<ArgumentException>(() => server.Db.Database("analytics\n"));
    }
}
