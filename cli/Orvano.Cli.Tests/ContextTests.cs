using Orvano.Cli.Commands.Context;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano context</c> (spec 0070, AC-22).</summary>
public sealed class ContextTests : IDisposable
{
    private const string Overview = """
        {"project":{"id":"prj_01jf0000000000000000000000","name":"blog","organization_id":"org_1","created_at":"2026-12-08T12:00:00Z"},
         "caller":{"type":"account","role":"admin"},"urls":{"api":"https://orvano.example.com"},"database":null,"next_steps":[]}
        """;

    private const string Schema = """
        {"version":3,"updated_at":"2026-12-08T12:00:00Z","tables":[{"name":"posts","columns":[
          {"name":"id","type":"uuid","required":true,"default":"gen_random_uuid()","values":null,"references":null,"on_delete":null,"system":true,"bucket":null,"on_row_delete":null},
          {"name":"title","type":"text","required":true,"default":null,"values":null,"references":null,"on_delete":null,"system":false,"bucket":null,"on_row_delete":null},
          {"name":"author_id","type":"uuid","required":false,"default":null,"values":null,"references":"users","on_delete":"cascade","system":false,"bucket":null,"on_row_delete":null},
          {"name":"state","type":"enum","required":true,"default":"draft","values":["draft","live"],"references":null,"on_delete":null,"system":false,"bucket":null,"on_row_delete":null},
          {"name":"cover","type":"file","required":false,"default":null,"values":null,"references":null,"on_delete":null,"system":false,"bucket":"covers","on_row_delete":"keep"}],
          "indexes":[],"rules":{"read":["anyone"],"create":["users"],"update":["owner"],"delete":[]}}]}
        """;

    private const string Databases = """
        {"data":[{"id":"prj_01jf0000000000000000000000","name":"default","type":"postgres","default":true,"table_count":1,"created_at":"2026-12-08T12:00:00Z"}],"next_cursor":null}
        """;

    private readonly TestCli _cli = new();

    public ContextTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    private void Everything(bool functionsRefused = false)
    {
        _cli.Api.On(HttpMethod.Get, "/v1/project/overview", 200, Overview);
        _cli.Api.On(HttpMethod.Get, "/v1/db/databases?limit=200", 200, Databases);
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, Schema);
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=200", 200, """
            {"data":[{"id":"bkt_1","name":"covers","public":true,"max_file_size":5242880,"allowed_mime_types":["image/png"],"rules":{"read":["anyone"]},"secret_note":"x"}],
             "next_cursor":"b2"}
            """);
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=200&cursor=b2", 200, """
            {"data":[{"id":"bkt_2","name":"private","public":false,"max_file_size":1024,"allowed_mime_types":[]}],"next_cursor":null}
            """);
        if (functionsRefused)
        {
            _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=200", _ => Problem(403, "auth.scope_required"));
        }
        else
        {
            _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=200", 200, """
                {"data":[{"id":"fnc_1","name":"hello","runtime":"node22","active_deployment":{"id":"dpl_1","build_id":"bld_1","activated_at":null}},
                         {"id":"fnc_2","name":"draft","runtime":"python3.13","active_deployment":null}],"next_cursor":null}
                """);
        }

        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", 200, """{"password":true,"magic_link":false,"passcode":true,"sign_up":true,"updated_at":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/oauth_providers?limit=200", 200, """
            {"data":[{"provider":"google","configured":true,"enabled":true,"client_id":"google-client-id","has_secret":true,"callback_url":"https://x/cb"},
                     {"provider":"github","configured":true,"enabled":false,"client_id":"gh-client-id","has_secret":true,"callback_url":"https://x/cb"}],"next_cursor":null}
            """);
    }

    [Fact]
    public async Task Context_prints_a_markdown_summary_of_structure_and_names()
    {
        Everything();

        Assert.Equal(0, await _cli.RunAsync("context"));
        var text = _cli.Out;
        Assert.StartsWith("# Orvano project blog (prj_01jf0000000000000000000000)\n\nInstance: https://orvano.example.com\n\n## Databases\n\n### Database default (postgres)\n\n#### posts\n", text, StringComparison.Ordinal);
        Assert.Contains("- title: text\n", text, StringComparison.Ordinal);
        Assert.Contains("- author_id: uuid? -> users\n", text, StringComparison.Ordinal);
        Assert.Contains("- state: enum (one of draft, live)\n", text, StringComparison.Ordinal);
        Assert.Contains("- cover: file? (files in covers)\n", text, StringComparison.Ordinal);
        Assert.Contains("- rules: read anyone; create users; update owner; delete nobody\n", text, StringComparison.Ordinal);
        Assert.Contains("- covers: public, up to 5 MiB, types image/png\n", text, StringComparison.Ordinal);
        Assert.Contains("- private: private, up to 1 KiB, any type\n", text, StringComparison.Ordinal);
        Assert.Contains("- hello: node22, deployed\n", text, StringComparison.Ordinal);
        Assert.Contains("- draft: python3.13, not deployed\n", text, StringComparison.Ordinal);
        Assert.Contains("- methods: password, passcode, sign up\n", text, StringComparison.Ordinal);
        Assert.Contains("- OAuth providers: google\n", text, StringComparison.Ordinal);
        foreach (var hidden in new[] { "client-id", "secret", "callback", "org_1", "admin", "gen_random_uuid" })
        {
            Assert.DoesNotContain(hidden, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Json_holds_only_the_whitelisted_fields()
    {
        Everything();

        Assert.Equal(0, await _cli.RunAsync("context", "--json"));
        var json = _cli.OutJson.AsObject();
        Assert.Equal(["url", "project", "databases", "buckets", "functions", "auth"], json.Select(p => p.Key));
        Assert.Equal(["name", "type", "tables"], json["databases"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["id", "name"], json["project"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["name", "columns", "rules"], json["databases"]![0]!["tables"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["name", "public", "max_file_size", "allowed_mime_types"], json["buckets"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(2, json["buckets"]!.AsArray().Count);
        Assert.Equal(["name", "runtime", "active"], json["functions"]![0]!.AsObject().Select(p => p.Key));
        Assert.True(json["functions"]![0]!["active"]!.GetValue<bool>());
        Assert.Equal(["password", "magic_link", "passcode", "sign_up"], json["auth"]!["sign_in_methods"]!.AsObject().Select(p => p.Key));
        Assert.Equal("google", json["auth"]!["oauth_providers"]!.AsArray().Single()!.GetValue<string>());

        // A column's default is a value a person typed, so it stays out as in the Markdown.
        var columns = json["databases"]![0]!["tables"]![0]!["columns"]!.AsArray();
        Assert.Equal(5, columns.Count);
        Assert.All(columns, c => Assert.False(c!.AsObject().ContainsKey("default")));
        Assert.Equal("draft,live", string.Join(',', columns[3]!["values"]!.AsArray().Select(v => v!.GetValue<string>())));
        Assert.DoesNotContain("client-id", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_note", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_section_is_not_shown_and_the_command_still_succeeds()
    {
        Everything(functionsRefused: true);

        Assert.Equal(0, await _cli.RunAsync("context"));
        Assert.Contains("## Functions\n\n" + ContextCommand.NotShown, _cli.Out, StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("context", "--json"));
        Assert.Null(_cli.OutJson["functions"]);
        Assert.True(_cli.OutJson.AsObject().ContainsKey("functions"));
    }

    [Fact]
    public async Task Any_other_failure_ends_the_command()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", _ => Problem(404, "project.not_found"));
        Everything();
        Assert.Equal(5, await _cli.RunAsync("context"));
    }

    [Fact]
    public async Task An_empty_project_says_none_yet()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/project/overview", 200, Overview);
        _cli.Api.On(HttpMethod.Get, "/v1/db/databases?limit=200", 200, Databases);
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":0,"updated_at":null,"tables":[]}""");
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=200", 200, """{"data":[],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=200", 200, """{"data":[],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", _ => Problem(403, "auth.scope_required"));
        _cli.Api.On(HttpMethod.Get, "/v1/oauth_providers?limit=200", 200, """{"data":[],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("context"));
        Assert.Contains("## Databases\n\n### Database default (postgres)\n\nNo tables yet.\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("- methods: " + ContextCommand.NotShown, _cli.Out, StringComparison.Ordinal);
        Assert.Contains("- OAuth providers: none", _cli.Out, StringComparison.Ordinal);
    }
}
