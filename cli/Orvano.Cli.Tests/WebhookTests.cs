using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano webhooks list</c> (spec 0057), <c>messages</c>, <c>replay</c> and <c>test</c> (spec 0058, AC-19).</summary>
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

    private const string Failed = """{"id":"msg_01m9kmrjfqfgh8fwfsf42ebt21","webhook_id":"whk_01m9kmrjfqfgh8fwfsf42ebt11","event_id":"evt_01m9kmrjfqfgh8fwfsf42ebt21","event_type":"db.row.created","test":false,"status":"failed","attempt_count":8,"next_attempt_at":null,"response_status":500,"error":"http_status","duration_ms":40,"created_at":"2026-12-11T12:01:00Z","completed_at":"2026-12-12T09:00:00Z"}""";

    private const string Pending = """{"id":"msg_01m9kmrjfqfgh8fwfsf42ebt22","webhook_id":"whk_01m9kmrjfqfgh8fwfsf42ebt11","event_id":"evt_01m9kmrjfqfgh8fwfsf42ebt22","event_type":"webhook.test","test":true,"status":"pending","attempt_count":0,"next_attempt_at":"2026-12-11T12:02:00Z","response_status":null,"error":null,"duration_ms":null,"created_at":"2026-12-11T12:02:00Z","completed_at":null}""";

    private const string Messages = "/v1/webhooks/whk_01m9kmrjfqfgh8fwfsf42ebt11/messages";

    [Fact]
    public async Task Messages_lists_the_newest_with_the_last_answer_and_filters_by_status()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, $"{Messages}?limit=100", 200, $$"""{"data":[{{Pending}},{{Failed}}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, $"{Messages}?limit=100&status=failed", 200, $$"""{"data":[{{Failed}}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("webhooks", "messages", "whk_01m9kmrjfqfgh8fwfsf42ebt11"));
        Assert.Contains("ID\tCREATED\tEVENT\tSTATUS\tTRIES\tLAST ANSWER", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("webhook.test (test)\tpending\t0\t-", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("db.row.created\tfailed\t8\t500 (http_status)", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Showing the newest 100.", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[^1].Header("Orvano-Project"));

        Assert.Equal(0, await _cli.RunAsync("webhooks", "messages", "whk_01m9kmrjfqfgh8fwfsf42ebt11", "--status", "failed", "--json"));
        Assert.Equal("failed", _cli.OutJson["data"]![0]!["status"]!.GetValue<string>());
        Assert.False(_cli.OutJson["more"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Messages_refuses_a_status_it_does_not_know_before_any_call()
    {
        _cli.SignIn();
        _cli.Link();
        Assert.NotEqual(0, await _cli.RunAsync("webhooks", "messages", "whk_01m9kmrjfqfgh8fwfsf42ebt11", "--status", "lost"));
        Assert.Contains("--status lost is not a message status.", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.StartsWith(Messages, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replay_and_test_post_in_the_project_and_say_where_to_look()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, $"{Messages}/msg_01m9kmrjfqfgh8fwfsf42ebt21/replay", 200, Failed.Replace("\"failed\"", "\"pending\"", StringComparison.Ordinal));
        _cli.Api.On(HttpMethod.Post, "/v1/webhooks/whk_01m9kmrjfqfgh8fwfsf42ebt11/send_test", 200, Pending);

        Assert.Equal(0, await _cli.RunAsync("webhooks", "replay", "whk_01m9kmrjfqfgh8fwfsf42ebt11", "msg_01m9kmrjfqfgh8fwfsf42ebt21"));
        Assert.Contains("Replaying msg_01m9kmrjfqfgh8fwfsf42ebt21. See how it went with: orvano webhooks messages whk_01m9kmrjfqfgh8fwfsf42ebt11", _cli.Out, StringComparison.Ordinal);
        var replay = Assert.Single(_cli.Api.To(HttpMethod.Post, $"{Messages}/msg_01m9kmrjfqfgh8fwfsf42ebt21/replay"));
        Assert.Equal(TestCli.ProjectId, replay.Header("Orvano-Project"));
        Assert.Equal("{}", replay.Body);

        Assert.Equal(0, await _cli.RunAsync("webhooks", "test", "whk_01m9kmrjfqfgh8fwfsf42ebt11", "--json"));
        Assert.True(_cli.OutJson["message"]!["test"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_refused_replay_shows_the_servers_words()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, $"{Messages}/msg_01m9kmrjfqfgh8fwfsf42ebt21/replay", 409,
            """{"type":"https://orvano.dev/errors/webhook_message.not_final","title":"Message not final","status":409,"code":"webhook_message.not_final","detail":"This message is still being delivered.","hint":"Wait until it ends, then replay it."}""");
        Assert.NotEqual(0, await _cli.RunAsync("webhooks", "replay", "whk_01m9kmrjfqfgh8fwfsf42ebt11", "msg_01m9kmrjfqfgh8fwfsf42ebt21"));
        Assert.Contains("This message is still being delivered.", _cli.Error, StringComparison.Ordinal);
    }
}
