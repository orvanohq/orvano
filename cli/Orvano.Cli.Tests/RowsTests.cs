using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano db rows list|get|count|insert|update|delete</c> (spec 0032, AC-23).</summary>
public sealed class RowsTests : IDisposable
{
    private const string Rows = "/v1/db/default/tables/posts/rows";
    private const string Id = "0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b";

    private readonly TestCli _cli = new();

    public RowsTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task List_passes_the_query_and_follows_every_cursor_with_all()
    {
        _cli.Api.On(HttpMethod.Get, Rows + "?filter=published.eq.true&sort=-created_at&select=id%2Ctitle&limit=2", 200, """{"data":[{"id":"a"},{"id":"b"}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, Rows + "?filter=published.eq.true&sort=-created_at&select=id%2Ctitle&limit=2&cursor=c1", 200, """{"data":[{"id":"c"}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "list", "posts", "--filter", "published.eq.true", "--sort", "-created_at", "--select", "id,title", "--limit", "2", "--all", "--json"));

        Assert.Equal(["a", "b", "c"], _cli.OutJson["data"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()));
        Assert.Null(_cli.OutJson["next_cursor"]);
        Assert.All(_cli.Api.Requests, r => Assert.Equal(TestCli.ProjectId, r.Header("Orvano-Project")));
    }

    [Fact]
    public async Task List_prints_one_page_and_names_the_next_cursor()
    {
        _cli.Api.On(HttpMethod.Get, Rows, 200, """{"data":[{"id":"a"}],"next_cursor":"c1"}""");

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "list", "posts"));

        Assert.Contains("""{"id":"a"}""", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("--cursor c1", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "list", "posts", "--all", "--cursor", "c1"));
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "list", "posts", "--limit", "500"));
    }

    [Fact]
    public async Task Get_and_count_read_one_row_and_a_count()
    {
        _cli.Api.On(HttpMethod.Get, $"{Rows}/{Id}?select=title", 200, """{"title":"Hi"}""");
        _cli.Api.On(HttpMethod.Get, Rows + "/count?filter=title.contains.hi", 200, """{"count":3}""");

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "get", "posts", Id, "--select", "title", "--json"));
        Assert.Equal("Hi", _cli.OutJson["row"]!["title"]!.GetValue<string>());
        Assert.Equal(0, await _cli.RunAsync("db", "rows", "count", "posts", "--filter", "title.contains.hi", "--json"));
        Assert.Equal(3, _cli.OutJson["count"]!.GetValue<long>());
    }

    [Fact]
    public async Task An_agent_token_reads_rows_in_its_own_project_with_no_link()
    {
        using var agent = new TestCli();
        agent.SignInAgent();
        agent.Api.On(HttpMethod.Get, Rows, 200, """{"data":[{"id":"a"}],"next_cursor":null}""");

        Assert.Equal(0, await agent.RunAsync("db", "rows", "list", "posts", "--json"));
        Assert.Equal(TestCli.ProjectId, agent.Api.Requests[^1].Header("Orvano-Project"));

        Assert.Equal(2, await agent.RunAsync("db", "rows", "list", "posts", "--project", "prj_01jf9999999999999999999999", "--json"));
        Assert.Equal("cli.project_mismatch", agent.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Insert_sends_an_object_to_create_and_an_array_to_bulk()
    {
        _cli.Api.On(HttpMethod.Post, Rows, 201, """{"id":"a","title":"One"}""");
        _cli.Api.On(HttpMethod.Post, Rows + "/bulk", 201, """{"data":[{"id":"b"},{"id":"c"}]}""");

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "insert", "posts", "--data", """{"title":"One"}""", "--json"));
        Assert.Equal("One", _cli.OutJson["row"]!["title"]!.GetValue<string>());
        Assert.Equal("One", _cli.Api.To(HttpMethod.Post, Rows)[0].Json!["title"]!.GetValue<string>());
        Assert.NotNull(_cli.Api.To(HttpMethod.Post, Rows)[0].Header("Idempotency-Key"));

        _cli.Input = """[{"title":"Two"},{"title":"Three"}]""";
        Assert.Equal(0, await _cli.RunAsync("db", "rows", "insert", "posts", "--file", "-", "--json"));
        Assert.Equal(2, _cli.OutJson["data"]!.AsArray().Count);
        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, Rows + "/bulk")[0].Json!["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task Insert_and_update_refuse_a_bad_body_before_any_call()
    {
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "insert", "posts", "--json"));
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "insert", "posts", "--data", "{", "--json"));
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "insert", "posts", "--data", "[]", "--json"));
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "insert", "posts", "--data", "5", "--json"));
        Assert.Equal(2, await _cli.RunAsync("db", "rows", "update", "posts", Id, "--data", "[{}]", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.StartsWith(Rows, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_and_delete_send_the_change_and_a_dry_run_changes_nothing()
    {
        _cli.Api.On(HttpMethod.Patch, $"{Rows}/{Id}", 200, """{"id":"x","title":"New"}""");
        _cli.Api.On(HttpMethod.Delete, $"{Rows}/{Id}", _ => Empty(204), _ => Json(200, """{"dry_run":true,"status":204,"result":null,"effects":{"events":[],"sql":[],"files":[]}}"""));

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "update", "posts", Id, "--data", """{"title":"New"}""", "--json"));
        Assert.Equal("New", _cli.OutJson["row"]!["title"]!.GetValue<string>());
        Assert.Equal(0, await _cli.RunAsync("db", "rows", "delete", "posts", Id, "--json"));
        Assert.Equal(0, await _cli.RunAsync("db", "rows", "delete", "posts", Id, "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Equal("true", _cli.Api.To(HttpMethod.Delete, $"{Rows}/{Id}")[1].Header("Orvano-Dry-Run"));
    }

    [Fact]
    public async Task A_problem_maps_to_its_exit_code()
    {
        _cli.Api.On(HttpMethod.Get, Rows + "?filter=titel.eq.x", _ => Problem(400, "db.column_not_found", "The table posts has no column 'titel'.", "Did you mean 'title'?"));
        _cli.Api.On(HttpMethod.Delete, $"{Rows}/{Id}", _ => Problem(404, "db.row_not_found"));

        Assert.Equal(6, await _cli.RunAsync("db", "rows", "list", "posts", "--filter", "titel.eq.x", "--json"));
        Assert.Equal("db.column_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(5, await _cli.RunAsync("db", "rows", "delete", "posts", Id, "--json"));
    }
}
