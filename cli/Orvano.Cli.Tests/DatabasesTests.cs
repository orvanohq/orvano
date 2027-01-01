using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>
/// <c>--database</c> on the per database commands and <c>orvano databases delete</c> (spec 0094, AC-23, AC-24; the
/// client review's finding that neither had a test).
/// </summary>
public sealed class DatabasesTests : IDisposable
{
    private const string Pending = """{"pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    // covers: spec 0094, AC-24
    [Fact]
    public async Task Rows_and_types_go_to_the_named_database_and_default_when_none_is_named()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/db/analytics/tables/events/rows", 200, """{"data":[{"id":"a"}],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/tables/events/rows", 200, """{"data":[],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/db/analytics/types?lang=ts", 200,
            """{"lang":"ts","schema_version":1,"file_name":"orvano-types.ts","content":"export type Json = string;\n"}""");

        Assert.Equal(0, await _cli.RunAsync("db", "rows", "list", "events", "--database", "analytics", "--json"));
        Assert.Equal("a", _cli.OutJson["data"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(0, await _cli.RunAsync("db", "rows", "list", "events", "--json"));
        Assert.Empty(_cli.OutJson["data"]!.AsArray());
        Assert.Equal(0, await _cli.RunAsync("types", "--lang", "ts", "--database", "analytics"));
        Assert.Equal("export type Json = string;\n", _cli.Out);

        Assert.Single(_cli.Api.To(HttpMethod.Get, "/v1/db/analytics/tables/events/rows"));
        Assert.Single(_cli.Api.To(HttpMethod.Get, "/v1/db/default/tables/events/rows"));
        Assert.Single(_cli.Api.To(HttpMethod.Get, "/v1/db/analytics/types?lang=ts"));
    }

    // covers: spec 0094, AC-24
    [Fact]
    public async Task A_bad_database_name_is_refused_before_any_request()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("db", "rows", "list", "events", "--database", "Analytics"));
        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "status", "--database", "../default"));
        Assert.Empty(_cli.Api.Requests);
    }

    // covers: spec 0094, AC-23
    [Fact]
    public async Task Migrate_new_writes_into_the_databases_own_folder()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "new", "add_events", "--database", "analytics", "--json"));

        var path = Path.Combine(_cli.MigrationsFolder, "analytics", "20261208120000_add_events.json");
        Assert.Equal(path, _cli.OutJson["path"]!.GetValue<string>());
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_cli.MigrationsFolder));
        Assert.Empty(_cli.Api.Requests);
    }

    // covers: spec 0094, AC-7, AC-8
    [Fact]
    public async Task A_person_deletes_with_yes_and_the_name_confirmed_and_an_agent_asks_for_approval()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("databases", "delete", "shop", "--confirm", "shop", "--yes"));
        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop"));

        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/v1/db/databases/shop/request_delete", 200, Pending);
        Assert.Equal(10, await _cli.RunAsync("databases", "delete", "shop", "--reason", "Old shop", "--json"));
        Assert.Equal("cli.approval_pending", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal("Old shop", _cli.Api.To(HttpMethod.Post, "/v1/db/databases/shop/request_delete").Single().Json!["reason"]!.GetValue<string>());
        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/db/databases/shop?confirm=shop"));

        // A script that still passes --confirm goes on working.
        Assert.Equal(10, await _cli.RunAsync("databases", "delete", "shop", "--confirm", "shop", "--json"));
    }

    // covers: spec 0094, AC-7
    [Fact]
    public async Task A_person_who_leaves_out_the_name_is_told_before_any_call()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("databases", "delete", "shop", "--yes", "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("--confirm", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }
}
