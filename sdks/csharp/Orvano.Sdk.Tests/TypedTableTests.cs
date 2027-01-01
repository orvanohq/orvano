using System.Text.Json.Nodes;
using Orvano.Sdk.Tests.Support;
using Orvano.Types;
using JsonObject = System.Text.Json.Nodes.JsonObject;

namespace Orvano.Sdk.Tests;

/// <summary>
/// Spec 0073, AC-9, AC-11 and AC-12 on the committed golden (<c>Types/OrvanoTypes.cs</c>): <c>Db.Table</c> with typed
/// columns, a generated row's reads and writes, and the presence rules of the insert and update classes.
/// </summary>
public sealed class TypedTableTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string PostJson = """
        {"id":"row_1","created_at":"2026-01-02T03:04:05.123456Z","updated_at":"2026-01-02T03:04:05.123456Z","owner_id":null,
         "title":"Hello","body":null,"status":"in review","published":true,"views":3,"price":"9.50","meta":{"a":[1,2]},
         "cover":{"id":"fil_1","url":"https://x/sig","expires_at":"2026-01-02T04:00:00.000000Z"},"published_at":null,
         "author_id":"row_9","parent_id":null,"class":"x","unknown":42,
         "author":{"id":"row_9","created_at":"2026-01-01T00:00:00.000000Z","updated_at":"2026-01-01T00:00:00.000000Z",
                   "owner_id":null,"name":"Ada","bio":null,"settings":{},"born_on":null}}
        """;

    private static Post Read() => Post.FromJson(JsonNode.Parse(PostJson)!.AsObject());

    [Fact]
    public async Task A_typed_query_sends_its_filters_order_and_expansion_and_answers_rows()
    {
        var handler = new FakeHandler().Json(200, $$"""{"data":[{{PostJson}}],"next_cursor":null}""");
        using var server = Fakes.Server(handler);
        var posts = Tables.Posts;

        var page = await server.Db.Table(posts)
            .Where(posts.Title.Contains("he"))
            .Where(posts.Views.Gte(3))
            .Where(posts.Status.In(PostStatus.Draft, PostStatus.InReview))
            .Where(posts.PublishedAt.IsNull())
            .OrderByDescending(posts.CreatedAt)
            .Expand(posts.Author)
            .Expand(posts.Author)
            .Limit(5)
            .PageAsync(Token);

        var query = Uri.UnescapeDataString(handler.Seen[0].Uri.Query);
        Assert.Equal(
            "?filter=title.contains.\"he\",views.gte.3,status.in.(\"draft\",\"in review\"),published_at.is_null.true&sort=-created_at&select=*,author:author_id(*)&limit=5",
            query);
        Assert.Equal("/v1/db/default/posts", handler.Seen[0].Uri.AbsolutePath);
        var post = Assert.Single(page.Data);
        Assert.Equal("Hello", post.Title);
        Assert.Equal("Ada", post.Author!.Name);
        Assert.Null(post.Parent);
    }

    [Fact]
    public void A_row_reads_every_column_type_and_ignores_unknown_keys()
    {
        var post = Read();

        Assert.Equal("row_1", post.Id);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234560), post.CreatedAt);
        Assert.Null(post.OwnerId);
        Assert.Null(post.Body);
        Assert.Equal(PostStatus.InReview, post.Status);
        Assert.True(post.Published);
        Assert.Equal(3L, post.Views);
        Assert.Equal("9.50", post.Price);
        Assert.Equal("""{"a":[1,2]}""", post.Meta!.ToJsonString());
        Assert.Equal(new OrvanoFileLink("fil_1", "https://x/sig", new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero)), post.Cover);
        Assert.Null(post.PublishedAt);
        Assert.Equal("x", post.Class);
    }

    [Fact]
    public void A_missing_nullable_key_reads_as_null()
    {
        var json = JsonNode.Parse(PostJson)!.AsObject();
        json.Remove("body");
        json.Remove("cover");
        json.Remove("meta");
        json.Remove("author");

        var post = Post.FromJson(json);

        Assert.Null(post.Body);
        Assert.Null(post.Cover);
        Assert.Null(post.Meta);
        Assert.Null(post.Author);
    }

    [Theory]
    [InlineData("title", null)]
    [InlineData("title", "7")]
    [InlineData("views", "\"3\"")]
    [InlineData("views", "1.5")]
    [InlineData("published", "\"true\"")]
    [InlineData("created_at", "\"yesterday\"")]
    [InlineData("status", "1")]
    public void A_missing_or_wrongly_typed_required_key_throws_naming_the_column(string column, string? value)
    {
        var json = JsonNode.Parse(PostJson)!.AsObject();
        json.Remove(column);
        if (value is not null)
        {
            json[column] = JsonNode.Parse(value);
        }

        var error = Assert.Throws<FormatException>(() => Post.FromJson(json));
        Assert.Contains($"posts.{column}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_writes_wire_names_and_the_expanded_row_only_when_set()
    {
        var json = Read().ToJson();

        Assert.Equal("in review", json["status"]!.GetValue<string>());
        Assert.Equal("2026-01-02T03:04:05.123456Z", json["created_at"]!.GetValue<string>());
        Assert.Equal("fil_1", json["cover"]!["id"]!.GetValue<string>());
        Assert.Equal("Ada", json["author"]!["name"]!.GetValue<string>());
        Assert.False(json.ContainsKey("parent"));
        Assert.False(json.ContainsKey("unknown"));
        Assert.Null(json["published_at"]);
        Assert.True(json.ContainsKey("published_at"));
    }

    [Fact]
    public void Two_reads_of_one_row_are_equal_and_a_json_value_compares_by_content()
    {
        var first = Read();
        var second = Read();

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, second with { Meta = JsonNode.Parse("""{"a":[2,1]}""") });
        Assert.NotEqual(first, second with { Views = 4 });
    }

    [Fact]
    public void An_insert_sends_only_the_properties_assigned_and_null_for_a_nullable_one()
    {
        var insert = new PostInsert { Title = "Hi", Body = null, PublishedAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.FromHours(2)) };

        Assert.Equal("""{"title":"Hi","body":null,"published_at":"2026-03-01T10:00:00.000000Z"}""", insert.ToJson().ToJsonString());
        Assert.True(insert.IsSet("body"));
        Assert.False(insert.IsSet("views"));
        Assert.False(insert.IsSet("id"));
    }

    [Fact]
    public void An_insert_writes_each_column_type()
    {
        var insert = new PostInsert
        {
            Title = "T",
            Status = PostStatus.Published,
            Published = false,
            Views = 0,
            Meta = JsonNode.Parse("""{"k":1}"""),
            Cover = "fil_2",
            AuthorId = "row_9",
        };

        Assert.Equal(
            """{"title":"T","status":"published","published":false,"views":0,"meta":{"k":1},"cover":"fil_2","author_id":"row_9"}""",
            insert.ToJson().ToJsonString());
    }

    [Fact]
    public void A_required_column_assigned_null_throws_at_ToJson()
    {
        var insert = new PostInsert { Title = null! };
        var update = new PostUpdate { Title = null! };

        Assert.Contains("posts.title", Assert.Throws<ArgumentException>(insert.ToJson).Message, StringComparison.Ordinal);
        Assert.Contains("posts.title", Assert.Throws<ArgumentException>(update.ToJson).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_update_sends_only_what_was_assigned_and_reads_the_answer()
    {
        var handler = new FakeHandler().Json(200, PostJson);
        using var server = Fakes.Server(handler);

        var post = await server.Db.Table(Tables.Posts).UpdateAsync("row_1", new PostUpdate { Body = null, Views = 4 }, cancellationToken: Token);

        Assert.Equal(HttpMethod.Patch, handler.Seen[0].Method);
        Assert.Equal("/v1/db/default/posts/row_1", handler.Seen[0].Uri.AbsolutePath);
        Assert.Equal("""{"body":null,"views":4}""", handler.Seen[0].Text);
        Assert.Equal("Hello", post.Title);
    }

    [Fact]
    public async Task A_write_on_a_filtered_typed_query_throws_before_sending()
    {
        var handler = new FakeHandler();
        using var server = Fakes.Server(handler);
        var filtered = server.Db.Table(Tables.Posts).Where(Tables.Posts.Views.Gt(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => filtered.InsertAsync(new PostInsert { Title = "x" }, cancellationToken: Token));
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public void Enum_values_keep_unknown_values_and_list_the_known_ones()
    {
        Assert.Equal([PostStatus.Draft, PostStatus.Published, PostStatus.InReview], PostStatus.Values);
        Assert.Equal("archived", PostStatus.From("archived").Value);
        Assert.Equal("\"; throw 1; \"", StatusWeird.Throw1.Value);
        Assert.Equal("line\nbreak", StatusWeird.LineBreak.Value);
        Assert.Equal("value", StatusTag.Value_.Value);
    }

    [Fact]
    public void Hostile_table_names_get_their_own_types()
    {
        // The golden compiles with a System row and a JsonObject row beside global:: qualified BCL types; a file that
        // imports both namespaces picks one with an alias, as this one does.
        var system = Orvano.Types.System.FromJson(new JsonObject
        {
            ["id"] = "row_1",
            ["created_at"] = "2026-01-01T00:00:00.000000Z",
            ["updated_at"] = "2026-01-01T00:00:00.000000Z",
            ["value"] = "v",
        });

        Assert.Equal("v", system.Value);
        Assert.Null(system.Type);
        Assert.Equal("json_objects", Tables.JsonObjects.Name);
    }

    [Fact]
    public void Columns_named_like_a_generated_member_keep_their_own_value()
    {
        var insert = new MarkInsert { Title = "t", TitleSet = false, Kind = MarkKind.Clone_ };

        Assert.True(insert.IsSet("title"));
        Assert.True(insert.IsSet("title_set"));
        Assert.False(insert.IsSet("title_set_set"));
        Assert.Equal("""{"title":"t","title_set":false,"kind":"clone"}""", insert.ToJson().ToJsonString());
        Assert.Equal("""{"clone":"c"}""", new MarkUpdate { Clone = "c" }.ToJson().ToJsonString());
        Assert.Equal("clone", Tables.Marks.Clone.Name);
        // A table and an enum column whose type names a record already gives a method.
        Assert.Equal("to_strings", Tables.ToStrings.Name);
        Assert.Equal("all", PrintMembers_.All.Value);
    }
}
