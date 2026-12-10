using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano realtime rules</c> (spec 0044, AC-15).</summary>
public sealed class RoomRuleTests : IDisposable
{
    private const string Chat = """{"prefix":"chat","join":["users"],"send":["label:staff"],"created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z"}""";
    private const string Star = """{"prefix":"*","join":["any"],"send":[],"created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z"}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task List_walks_every_page_and_says_what_applies_without_a_rule()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=200", 200, $$"""{"data":[{{Chat}}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=200&cursor=c1", 200, """{"data":[],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "list"));

        Assert.Contains("PREFIX\tJOIN\tSEND", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("chat\tusers\tlabel:staff", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Rooms no rule matches: users may join and send.", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));

        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=200", 200, $$"""{"data":[{{Star}}],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "list", "--json"));
        Assert.Equal("*", _cli.OutJson["data"]![0]!["prefix"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_sends_the_lists_it_was_given_and_leaves_the_others_out()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/realtime/room_rules", 201, Chat);

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "create", "chat", "--send", "label:staff, users"));

        var sent = _cli.Api.To(HttpMethod.Post, "/v1/realtime/room_rules")[0];
        Assert.Equal("""{"prefix":"chat","send":["label:staff","users"]}""", sent.Body);
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Contains("chat: join users; send label:staff", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_takes_an_empty_list_and_needs_one_list()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Patch, "/v1/realtime/room_rules/%2A", 200, Star);

        Assert.Equal(2, await _cli.RunAsync("realtime", "rules", "update", "*", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "update", "*", "--send", "", "--json"));
        Assert.Equal("""{"send":[]}""", _cli.Api.Requests[0].Body);
        Assert.Empty(_cli.OutJson["room_rule"]!["send"]!.AsArray());
    }

    [Fact]
    public async Task Delete_and_dry_runs_change_nothing_when_asked()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Delete, "/v1/realtime/room_rules/chat", _ => Empty(204));
        _cli.Api.On(HttpMethod.Post, "/v1/realtime/room_rules", 200, Answers.DryRun(Chat));

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "delete", "chat", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["deleted"]!.GetValue<bool>());
        Assert.Equal("true", _cli.Api.Requests[0].Header("Orvano-Dry-Run"));

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "create", "chat", "--dry-run"));
        Assert.Contains("Dry run: the server would create chat", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("realtime", "rules", "delete", "chat"));
        Assert.Contains("deleted: true", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_from_the_server_keeps_its_code()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/realtime/room_rules", _ => Problem(409, "realtime.room_rule_exists"));

        Assert.NotEqual(0, await _cli.RunAsync("realtime", "rules", "create", "chat", "--json"));
        Assert.Equal("realtime.room_rule_exists", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }
}
