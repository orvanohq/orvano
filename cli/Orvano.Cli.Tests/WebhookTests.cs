using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano webhooks list</c> (spec 0057).</summary>
public sealed class WebhookTests : IDisposable
{
    private const string Hook = """{"id":"whk_01m9kmrjfqfgh8fwfsf42ebt11","url":"https://hooks.example.com/a","events":["db.posts.*","user.created"],"description":null,"enabled":true,"secret_rotated_at":null,"previous_secret_expires_at":null,"created_at":"2026-12-11T12:00:00Z","updated_at":"2026-12-11T12:00:00Z","last_delivery":{"id":"msg_01m9kmrjfqfgh8fwfsf42ebt12","event_type":"db.row.created","status":"failed","response_status":500,"error":"http_status","created_at":"2026-12-11T12:01:00Z","completed_at":"2026-12-11T12:01:01Z"}}""";

    private const string Off = """{"id":"whk_01m9kmrjfqfgh8fwfsf42ebt13","url":"https://hooks.example.com/b","events":["*"],"description":"Paused","enabled":false,"secret_rotated_at":null,"previous_secret_expires_at":null,"created_at":"2026-12-11T12:00:00Z","updated_at":"2026-12-11T12:00:00Z","last_delivery":null}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task List_walks_every_page_and_shows_the_last_delivery()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100", 200, $$"""{"data":[{{Hook}}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100&cursor=c1", 200, $$"""{"data":[{{Off}}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("webhooks", "list"));

        Assert.Contains("ID\tURL\tEVENTS\tENABLED\tLAST DELIVERY", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("https://hooks.example.com/a\tdb.posts.*,user.created\tyes\tfailed (500)", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("https://hooks.example.com/b\t*\tno\tnone", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));
    }

    [Fact]
    public async Task List_answers_json_and_an_empty_project_says_where_to_add_one()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100", 200, $$"""{"data":[{{Off}}],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("webhooks", "list", "--json"));
        Assert.False(_cli.OutJson["data"]![0]!["enabled"]!.GetValue<bool>());
        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());

        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100", 200, """{"data":[],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("webhooks", "list"));
        Assert.Contains("No webhooks in", _cli.Out, StringComparison.Ordinal);
    }
}
