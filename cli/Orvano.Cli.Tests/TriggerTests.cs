using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano functions triggers</c> (spec 0064, AC-21).</summary>
public sealed class TriggerTests : IDisposable
{
    private const string Path = "/v1/functions/hello/triggers";

    private const string Event = """{"id":"trg_01jb0000000000000000000001","function":"hello","kind":"event","events":["user.created","storage.file.*"],"cron":null,"time_zone":null,"description":null,"enabled":true,"next_run_at":null,"dropped_firings":0,"last_run":{"id":"run_01jb0000000000000000000001","outcome":"ok","started_at":"2026-12-12T10:00:00Z"},"created_at":"2026-12-12T09:00:00Z","updated_at":"2026-12-12T09:00:00Z"}""";
    private const string Cron = """{"id":"trg_01jb0000000000000000000002","function":"hello","kind":"cron","events":null,"cron":"0 3 * * *","time_zone":"Europe/Berlin","description":"Nightly","enabled":true,"next_run_at":"2026-12-13T02:00:00Z","dropped_firings":0,"last_run":null,"created_at":"2026-12-12T09:00:00Z","updated_at":"2026-12-12T09:00:00Z"}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task List_shows_each_trigger_with_what_fires_it_and_its_runs()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, Path, 200, $$"""{"data":[{{Event}},{{Cron}}]}""");

        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "list", "hello"));

        Assert.Contains("ID\tKIND\tON\tENABLED\tNEXT RUN\tLAST RUN", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("event\tuser.created,storage.file.*\tyes\t-\tok at 2026-12-12 10:00:00Z", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("cron\t0 3 * * * (Europe/Berlin)\tyes\t2026-12-13 02:00:00Z\tnone", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));

        _cli.Api.On(HttpMethod.Get, Path, 200, """{"data":[]}""");
        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "list", "hello"));
        Assert.Contains("hello has no triggers", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_sends_an_event_or_a_cron_trigger_and_refuses_both_or_neither()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, Path, 201, Event);

        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "add", "hello", "--event", "user.created", "--event", "storage.file.*"));
        var sent = _cli.Api.To(HttpMethod.Post, Path)[0];
        Assert.Equal("""{"kind":"event","events":["user.created","storage.file.*"]}""", sent.Body);
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Contains("Added trg_01jb0000000000000000000001 to hello: user.created,storage.file.*.", _cli.Out, StringComparison.Ordinal);

        _cli.Api.On(HttpMethod.Post, Path, 201, Cron);
        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "add", "hello", "--cron", "0 3 * * *", "--time-zone", "Europe/Berlin", "--description", "Nightly",
            "--disabled"));
        Assert.Equal("""{"kind":"cron","cron":"0 3 * * *","time_zone":"Europe/Berlin","description":"Nightly","enabled":false}""",
            _cli.Api.To(HttpMethod.Post, Path)[1].Body);
        Assert.Contains("Next run 2026-12-13 02:00:00Z.", _cli.Out, StringComparison.Ordinal);

        var before = _cli.Api.Requests.Count;
        Assert.Equal(2, await _cli.RunAsync("functions", "triggers", "add", "hello", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, await _cli.RunAsync("functions", "triggers", "add", "hello", "--event", "user.created", "--cron", "* * * * *"));
        Assert.Equal(2, await _cli.RunAsync("functions", "triggers", "add", "hello", "--event", "user.created", "--time-zone", "UTC"));
        Assert.Equal(before, _cli.Api.Requests.Count);
    }

    [Fact]
    public async Task Remove_and_dry_runs_change_nothing_when_asked()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Delete, $"{Path}/trg_01jb0000000000000000000001", _ => Empty(204));
        _cli.Api.On(HttpMethod.Post, Path, 200, Answers.DryRun(Event));

        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "remove", "hello", "trg_01jb0000000000000000000001", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.Equal("true", _cli.Api.Requests[0].Header("Orvano-Dry-Run"));

        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "add", "hello", "--event", "user.created", "--dry-run"));
        Assert.Contains("Dry run: the server would add a event trigger to hello", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("functions", "triggers", "remove", "hello", "trg_01jb0000000000000000000001"));
        Assert.Contains("Removed the trigger trg_01jb0000000000000000000001 from hello.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_from_the_server_keeps_its_code()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, Path, _ => Problem(422, "function_trigger.cron_invalid"));

        Assert.NotEqual(0, await _cli.RunAsync("functions", "triggers", "add", "hello", "--cron", "61 * * * *", "--json"));
        Assert.Equal("function_trigger.cron_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }
}
