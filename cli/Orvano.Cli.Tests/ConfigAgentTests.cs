using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>
/// What an agent's <c>orvano plan</c> and <c>apply</c> leave for a person (spec 0075, AC-10 and AC-19): a change that waits
/// for another one goes with it, and the rest is still applied.
/// </summary>
public sealed class ConfigAgentTests : IDisposable
{
    private const string Functions = "/v1/functions?limit=100";
    private const string Webhooks = "/v1/webhooks?limit=100";
    private const string None = """{"data":[],"next_cursor":null}""";
    private const string Worker = """{"id":"fnc_01jf0000000000000000000000","name":"worker","runtime":"node22","created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z","latest_build":null,"timeout_ms":30000,"memory_mb":512,"concurrency":2,"invoke":[],"active_deployment":null}""";
    private const string Hook = """{"id":"whk_01jf0000000000000000000001","url":"https://hooks.example.com/orvano","events":["user.created"],"description":null,"enabled":true,"secret":null}""";
    private const string File = """
        {
          "version": 1,
          "functions": { "worker": { "runtime": "node22", "source": "functions/worker", "triggers": [ { "kind": "cron", "cron": "0 3 * * *" } ] } },
          "webhooks": [ { "url": "https://hooks.example.com/orvano", "events": ["user.created"] } ]
        }
        """;

    private readonly TestCli _cli = new();

    public ConfigAgentTests()
    {
        _cli.SignInAgent();
        System.IO.File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), File);
        var source = Path.Combine(_cli.Work, "functions", "worker");
        Directory.CreateDirectory(source);
        System.IO.File.WriteAllText(Path.Combine(source, "index.js"), "export default () => new Response('hi');");
        _cli.Api.On(HttpMethod.Get, Webhooks, 200, None);
        _cli.Api.On(HttpMethod.Post, "/v1/webhooks", s => DryRun(s) ? Json(200, Answers.DryRun(Hook)) : Json(201, Hook));
    }

    public void Dispose() => _cli.Dispose();

    private static bool DryRun(Sent sent) => sent.Header("Orvano-Dry-Run") is not null;

    private static HttpResponseMessage NeedsAdmin => Problem(403, "agent.approval_required", "This agent token needs the admin scope.");

    // Every change sent for real, in order.
    private IReadOnlyList<string> Changes() =>
        [.. _cli.Api.Requests.Where(r => r.Method != HttpMethod.Get && !DryRun(r)).Select(r => $"{r.Method} {r.Path}")];

    private Dictionary<string, string> Who() => _cli.OutJson["changes"]!.AsArray()
        .ToDictionary(c => $"{c!["section"]} {c["action"]}", c => c!["who"]!.GetValue<string>());

    private IReadOnlyList<int> Left() => [.. _cli.OutJson["left"]!.AsArray().Select(l => l!["change"]!.GetValue<int>())];

    [Fact]
    public async Task A_change_of_a_new_function_the_server_keeps_for_a_person_is_left_and_the_rest_is_applied()
    {
        _cli.Api.On(HttpMethod.Get, Functions, 200, None);
        _cli.Api.On(HttpMethod.Post, "/v1/functions", s => DryRun(s) ? Json(200, Answers.DryRun(Worker)) : Json(201, Worker));
        _cli.Api.On(HttpMethod.Post, "/v1/functions/worker/triggers", _ => NeedsAdmin);
        _cli.Api.On(HttpMethod.Get, "/v1/functions/worker", 200, Worker);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/worker/builds?deploy=true", _ => NeedsAdmin);

        Assert.Equal(10, await _cli.RunAsync("apply", "--yes", "--json"));

        Assert.Equal("cli.person_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(["POST /v1/functions", "POST /v1/functions/worker/triggers", "POST /v1/functions/worker/builds?deploy=true", "POST /v1/webhooks"], Changes());
        Assert.Equal([1, 4], _cli.OutJson["applied"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal([2, 3], Left());
        Assert.All(_cli.OutJson["left"]!.AsArray(), l => Assert.Equal("person", l!["who"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_function_a_person_has_to_create_takes_its_triggers_and_deploy_with_it()
    {
        _cli.Api.On(HttpMethod.Get, Functions, 200, None);
        _cli.Api.On(HttpMethod.Post, "/v1/functions", _ => Problem(403, "auth.scope_required", "This token lacks functions.write."));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var who = Who();
        Assert.Equal("person", who["functions create"]);
        Assert.Equal("person", who["functions.triggers create"]);
        Assert.Equal("person", who["functions deploy"]);
        Assert.Equal("you", who["webhooks create"]);

        Assert.Equal(10, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal(["POST /v1/webhooks"], Changes());
        Assert.Equal([1, 2, 3], Left());
    }

    [Fact]
    public async Task The_migration_files_of_a_database_a_person_has_to_create_wait_for_it()
    {
        System.IO.File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), """
            { "version": 1, "databases": [ { "name": "analytics" } ], "database": { "migrations": "orvano/migrations" },
              "webhooks": [ { "url": "https://hooks.example.com/orvano", "events": ["user.created"] } ] }
            """);
        Directory.CreateDirectory(Path.Combine(_cli.MigrationsFolder, "analytics"));
        System.IO.File.WriteAllText(Path.Combine(_cli.MigrationsFolder, "analytics", "20261201000000_events.json"),
            """{"operations":[{"type":"drop_table","table":"events"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/db/databases", _ => Problem(403, "auth.scope_required", "This token lacks database.write."));

        Assert.Equal(0, await _cli.RunAsync("plan"));
        Assert.Contains("  + databases analytics  [person]\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("  1 migration file in analytics waits until a person creates the database.\n", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(10, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal(["POST /v1/webhooks"], Changes());
        Assert.Equal([1], Left());
    }

    [Fact]
    public async Task A_refusal_of_a_change_the_plan_checked_still_stops_the_apply()
    {
        _cli.Api.On(HttpMethod.Get, Functions, 200, None);
        _cli.Api.On(HttpMethod.Post, "/v1/functions", s => DryRun(s) ? Json(200, Answers.DryRun(Worker)) : NeedsAdmin);

        Assert.Equal(4, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal("agent.approval_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(["POST /v1/functions"], Changes());
    }
}
