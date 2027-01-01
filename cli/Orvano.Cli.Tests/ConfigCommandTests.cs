using System.Text.Json.Nodes;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano plan</c>, <c>apply</c>, <c>pull</c> and <c>db pull</c> through the fake API (spec 0075).</summary>
public sealed class ConfigCommandTests : IDisposable
{
    private const string Buckets = "/v1/storage/buckets?limit=100";
    private const string GoogleSecret = "g-secret-value-0075";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Bucket(string name, long size = 52428800, bool isPublic = false, string read = "[]") =>
        $$"""{"id":"bkt_01jf00000000000000000000{{name.Length:00}}","name":"{{name}}","public":{{(isPublic ? "true" : "false")}},"max_file_size":{{size}},"allowed_mime_types":[],"rules":{"read":{{read}},"create":[],"update":[],"delete":[]},"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}""";

    private static string Page(params string[] items) => $$"""{"data":[{{string.Join(",", items)}}],"next_cursor":null}""";

    private void File(string json) => System.IO.File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), json);

    private void Start(string file)
    {
        _cli.SignIn();
        _cli.Link();
        File(file);
    }

    private IReadOnlyList<Sent> Changes() => [.. _cli.Api.Requests.Where(r => r.Method != HttpMethod.Get && r.Header("Orvano-Dry-Run") is null)];

    [Fact]
    public async Task Plan_lists_creates_updates_and_deletes_checks_each_by_dry_run_and_changes_nothing()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "avatars": { "public": true }, "docs": { "max_file_size": 1048576 } } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("docs"), Bucket("old")));
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", 200, Answers.DryRun(Bucket("avatars", isPublic: true)));
        _cli.Api.On(HttpMethod.Patch, "/v1/storage/buckets/docs", 200, Answers.DryRun(Bucket("docs", 1048576), 200));
        _cli.Api.On(HttpMethod.Delete, "/v1/storage/buckets/old", 200, Answers.DryRun("null", 204));

        Assert.Equal(0, await _cli.RunAsync("plan"));
        Assert.Contains("  + storage.buckets avatars", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("  ~ storage.buckets docs", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("max_file_size: 52428800 → 1048576", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("  - storage.buckets old", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("1 to create, 1 to update, 1 to delete", _cli.Out, StringComparison.Ordinal);
        Assert.All(_cli.Api.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.Equal("true", r.Header("Orvano-Dry-Run")));
        Assert.Equal("""{"public":true,"name":"avatars"}""", _cli.Api.To(HttpMethod.Post, "/v1/storage/buckets")[0].Body);

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var plan = _cli.OutJson;
        Assert.Equal(["create", "update", "delete"], plan["changes"]!.AsArray().Select(c => c!["action"]!.GetValue<string>()));
        Assert.All(plan["changes"]!.AsArray(), c => Assert.True(c!["checked"]!.GetValue<bool>()));
        Assert.Equal("bucket:old", plan["changes"]![2]!["confirm"]!.GetValue<string>());
        Assert.True(plan["changes"]![2]!["destructive"]!.GetValue<bool>());
        Assert.Matches("^sha256:[0-9a-f]{64}$", plan["digest"]!.GetValue<string>());
        Assert.Equal(["auth.sign_in_methods", "auth.security", "auth.oauth_providers", "platforms", "databases", "database", "realtime.rooms", "email.topics",
            "email.templates", "functions", "secrets", "webhooks"], plan["unmanaged"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task A_bucket_delete_needs_yes_and_its_name_confirmed_when_the_cli_cannot_ask()
    {
        Start("""{ "version": 1, "storage": { "buckets": {} } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("old")));
        _cli.Api.On(HttpMethod.Delete, "/v1/storage/buckets/old", _ => Empty(204));

        Assert.Equal(8, await _cli.RunAsync("apply", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.confirmation_required", error["code"]!.GetValue<string>());
        Assert.Contains("--confirm bucket:old", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(8, await _cli.RunAsync("apply", "--yes"));
        Assert.Equal(8, await _cli.RunAsync("apply", "--confirm", "bucket:old"));
        Assert.Empty(Changes());

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--confirm", "bucket:old", "--json"));
        var deleted = Assert.Single(Changes());
        Assert.Equal(HttpMethod.Delete, deleted.Method);
        Assert.NotNull(deleted.Header("Idempotency-Key"));
        Assert.Equal([1], _cli.OutJson["applied"]!.AsArray().Select(n => n!.GetValue<int>()));
    }

    [Fact]
    public async Task Check_exits_7_on_drift_and_0_once_the_project_matches()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "docs": { "max_file_size": 1048576 } } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("docs")));
        _cli.Api.On(HttpMethod.Patch, "/v1/storage/buckets/docs", 200, Answers.DryRun(Bucket("docs", 1048576), 200));

        Assert.Equal(7, await _cli.RunAsync("plan", "--check", "--json"));
        Assert.Equal("cli.drift_detected", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(1, _cli.OutJson["summary"]!["update"]!.GetValue<int>());

        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("docs", 1048576)));
        Assert.Equal(0, await _cli.RunAsync("plan", "--check"));
        Assert.Contains("No changes. The project matches your files.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_check_stops_plan_and_apply_before_any_change()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "a": {}, "b": { "max_file_size": 1 } } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets",
            s => s.Json!["name"]!.GetValue<string>() == "a"
                ? Json(200, Answers.DryRun(Bucket("a")))
                : Problem(422, "storage.bucket_limit_invalid", "max_file_size ork_ABCDEFGHJKMNPQRSTVWXYZ0123456789 is too small.", "Pick 1 MiB or more."));

        Assert.Equal(6, await _cli.RunAsync("plan"));
        Assert.Contains("refused: storage.bucket_limit_invalid", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("ork_ABCDEFGHJKMNPQRSTVWXYZ0123456789", _cli.Out + _cli.Error, StringComparison.Ordinal);
        Assert.Contains("cli.plan_invalid", _cli.Error, StringComparison.Ordinal);

        Assert.Equal(6, await _cli.RunAsync("apply", "--yes"));
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task An_apply_cut_off_by_a_refused_connection_says_what_is_done_too()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "a": {}, "b": {} } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", s =>
        {
            var name = s.Json!["name"]!.GetValue<string>();
            return s.Header("Orvano-Dry-Run") is not null ? Json(200, Answers.DryRun(Bucket(name)))
                : name == "b" ? Refused(s)
                : Json(201, Bucket(name));
        });

        Assert.Equal(9, await _cli.RunAsync("apply", "--yes", "--json"));

        Assert.Equal("cli.network", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal("a", Assert.Single(_cli.ErrorJson["error"]!["applied"]!.AsArray())!["key"]!.GetValue<string>());
        Assert.Equal("b", Assert.Single(_cli.ErrorJson["error"]!["left"]!.AsArray())!["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_apply_that_stops_halfway_says_what_is_done_and_the_next_apply_finishes_the_rest()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "a": {}, "b": {}, "c": {} } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", s =>
        {
            var name = s.Json!["name"]!.GetValue<string>();
            return s.Header("Orvano-Dry-Run") is not null ? Json(200, Answers.DryRun(Bucket(name)))
                : name == "c" ? Problem(409, "storage.bucket_exists", "A bucket named c exists.")
                : Json(201, Bucket(name));
        });

        Assert.Equal(7, await _cli.RunAsync("apply", "--yes"));
        Assert.Contains("storage.bucket_exists", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Done before this failure: create storage.buckets a, create storage.buckets b.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Not done: create storage.buckets c.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(3, Changes().Count);

        Assert.Equal(7, await _cli.RunAsync("apply", "--yes", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("storage.bucket_exists", error["code"]!.GetValue<string>());
        Assert.Equal(
            """[{"change":1,"action":"create","section":"storage.buckets","key":"a"},{"change":2,"action":"create","section":"storage.buckets","key":"b"}]""",
            error["applied"]!.ToJsonString());
        Assert.Equal("""[{"change":3,"action":"create","section":"storage.buckets","key":"c","who":"you"}]""", error["left"]!.ToJsonString());

        _cli.Api.Requests.Clear();
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("a"), Bucket("b")));
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", s =>
            s.Header("Orvano-Dry-Run") is not null ? Json(200, Answers.DryRun(Bucket("c"))) : Json(201, Bucket("c")));
        Assert.Equal(0, await _cli.RunAsync("apply", "--yes"));
        var created = Assert.Single(Changes());
        Assert.Equal("c", created.Json!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_saved_plan_applies_only_while_the_project_and_files_are_as_planned()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "a": {} } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", s =>
            s.Header("Orvano-Dry-Run") is not null ? Json(200, Answers.DryRun(Bucket("a"))) : Json(201, Bucket("a")));

        var saved = Path.Combine(_cli.Work, "plan.json");
        Assert.Equal(0, await _cli.RunAsync("plan", "--out", saved));
        Assert.True(System.IO.File.Exists(saved));
        Assert.Equal(6, await _cli.RunAsync("plan", "--out", _cli.Work));

        // The bucket made by hand since: the plan is stale.
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("a")));
        Assert.Equal(7, await _cli.RunAsync("apply", "--plan", saved, "--yes"));
        Assert.Contains("cli.plan_stale", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(Changes());

        // A changed file is stale too, and the plan applies once both are as planned.
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        File("""{ "version": 1, "storage": { "buckets": { "a": { "public": true } } } }""");
        Assert.Equal(7, await _cli.RunAsync("apply", "--plan", saved, "--yes"));
        File("""{ "version": 1, "storage": { "buckets": { "a": {} } } }""");
        Assert.Equal(0, await _cli.RunAsync("apply", "--plan", saved, "--yes"));
        Assert.Single(Changes());
    }

    [Fact]
    public async Task Dry_run_apply_prints_the_plan_and_changes_nothing()
    {
        Start("""{ "version": 1, "storage": { "buckets": { "a": {} } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page());
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", 200, Answers.DryRun(Bucket("a")));

        Assert.Equal(0, await _cli.RunAsync("apply", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task An_agent_applies_what_it_may_asks_approval_for_a_delete_and_leaves_rules_for_a_person()
    {
        _cli.SignInAgent();
        File("""{ "version": 1, "storage": { "buckets": { "pics": { "max_file_size": 1048576, "public": true } } } }""");
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("old")));
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", s =>
            s.Header("Orvano-Dry-Run") is not null ? Json(200, Answers.DryRun(Bucket("pics", 1048576))) : Json(201, Bucket("pics", 1048576)));
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets/old/request_delete",
            _ => Json(200, """{"pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}"""));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var who = _cli.OutJson["changes"]!.AsArray().ToDictionary(c => $"{c!["key"]} {c["action"]}", c => c!["who"]!.GetValue<string>());
        Assert.Equal("you", who["pics create"]);
        Assert.Equal("person", who["pics update"]);
        Assert.Equal("approval", who["old request_delete"]);
        Assert.Equal("""{"max_file_size":1048576,"name":"pics"}""", _cli.Api.To(HttpMethod.Post, "/v1/storage/buckets")[0].Body);

        Assert.Equal(10, await _cli.RunAsync("apply", "--yes", "--confirm", "bucket:old", "--reason", "Moved to pics", "--json"));
        Assert.Equal("cli.approval_pending", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        var asked = _cli.Api.To(HttpMethod.Post, "/v1/storage/buckets/old/request_delete").Single();
        Assert.Equal("Moved to pics", asked.Json!["reason"]!.GetValue<string>());
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Patch || r.Method == HttpMethod.Delete);
        var result = JsonNode.Parse(_cli.Out)!;
        Assert.Equal("apr_01jf0000000000000000000000", result["approvals"]![0]!["approval_id"]!.GetValue<string>());
        Assert.Single(result["left"]!.AsArray());
    }

    [Fact]
    public async Task An_env_secret_is_sent_but_never_printed_saved_or_logged()
    {
        Start("""{ "version": 1, "auth": { "oauth_providers": { "google": { "enabled": true, "client_id": "web.apps.example.com", "client_secret": { "env": "GOOGLE_CLIENT_SECRET" } } } } }""");
        const string Unset = """{"provider":"google","configured":false,"enabled":false,"client_id":null,"native_client_ids":[],"has_secret":false}""";
        _cli.Api.On(HttpMethod.Get, "/v1/oauth_providers?limit=100", 200, Page(Unset));
        _cli.Api.On(HttpMethod.Patch, "/v1/oauth_providers/google", s =>
            s.Header("Orvano-Dry-Run") is not null
                ? Json(200, Answers.DryRun("""{"provider":"google","configured":true,"enabled":true,"client_id":"web.apps.example.com","native_client_ids":[],"has_secret":true}""", 200))
                : Json(200, """{"provider":"google","configured":true,"enabled":true,"client_id":"web.apps.example.com","native_client_ids":[],"has_secret":true}"""));

        Assert.Equal(2, await _cli.RunAsync("plan", "--json"));
        Assert.Equal("cli.env_missing", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        _cli.Env["GOOGLE_CLIENT_SECRET"] = GoogleSecret;
        var saved = Path.Combine(_cli.Work, "plan.json");
        Assert.Equal(0, await _cli.RunAsync("plan", "--out", saved, "--json"));
        var planText = _cli.Out + _cli.Error + System.IO.File.ReadAllText(saved);
        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--json"));
        var sent = _cli.Api.To(HttpMethod.Patch, "/v1/oauth_providers/google");
        Assert.All(sent, s => Assert.Equal(GoogleSecret, s.Json!["client_secret"]!.GetValue<string>()));
        Assert.DoesNotContain(GoogleSecret, planText + _cli.Out + _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pull_writes_the_file_with_env_references_and_refuses_to_overwrite_without_force()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", 200, """{"password":true,"magic_link":false,"passcode":false,"sign_up":true}""");
        _cli.Api.On(HttpMethod.Get, "/v1/auth/security_settings", 200, """{"limits":{"sign_in_per_ip":{"max":30,"window_seconds":300,"default":true}},"sign_in_lock":{"max_failures":5,"window_seconds":900},"password_min_length":{"value":8,"default":true},"breached_password_check":{"value":true,"default":true}}""");
        _cli.Api.On(HttpMethod.Get, "/v1/oauth_providers?limit=100", 200,
            Page("""{"provider":"google","configured":true,"enabled":true,"client_id":"web.apps.example.com","native_client_ids":[],"has_secret":true}"""));
        _cli.Api.On(HttpMethod.Get, "/v1/platforms?limit=100", 200, Page());
        _cli.Api.On(HttpMethod.Get, Buckets, 200, Page(Bucket("docs")));
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=100", 200, Page());
        _cli.Api.On(HttpMethod.Get, "/v1/email/topics?limit=100", 200, Page());
        _cli.Api.On(HttpMethod.Get, "/v1/email/templates?limit=100", 200, Page());
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=100", 200, Page());
        _cli.Api.On(HttpMethod.Get, "/v1/secrets?limit=100", 200, Page("""{"name":"STRIPE_KEY","created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}"""));
        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100", 200,
            Page("""{"id":"whk_01jf0000000000000000000000","url":"https://hooks.example.com/x?token=abc123","events":["user.created"],"description":null,"enabled":true}"""));

        Assert.Equal(0, await _cli.RunAsync("pull", "--json"));
        Assert.Equal(["GOOGLE_CLIENT_SECRET", "WEBHOOK_URL_1"], _cli.OutJson["env"]!.AsArray().Select(n => n!.GetValue<string>()));
        var text = System.IO.File.ReadAllText(Path.Combine(_cli.Work, "orvano.json"));
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", text, StringComparison.Ordinal);
        var file = JsonNode.Parse(text)!;
        Assert.Equal("GOOGLE_CLIENT_SECRET", file["auth"]!["oauth_providers"]!["google"]!["client_secret"]!["env"]!.GetValue<string>());
        Assert.Equal("WEBHOOK_URL_1", file["webhooks"]![0]!["url"]!["env"]!.GetValue<string>());
        Assert.Equal("""["STRIPE_KEY"]""", file["secrets"]!.ToJsonString());

        Assert.Equal(7, await _cli.RunAsync("pull"));
        Assert.Contains("cli.file_exists", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("pull", "--force"));
        Assert.Equal(text, System.IO.File.ReadAllText(Path.Combine(_cli.Work, "orvano.json")));
    }

    [Fact]
    public async Task A_migration_with_no_file_stops_apply_until_db_pull_writes_it()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200,
            Answers.Page(Answers.Migration("mig_01jf8k2m4q0000000000000001", "applied", "Add tags from the console!", version: 1)));

        Assert.Equal(7, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal("cli.migrations_not_in_files", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Assert.Equal(0, await _cli.RunAsync("db", "pull", "--json"));
        var written = Assert.Single(Directory.GetFiles(_cli.MigrationsFolder));
        Assert.EndsWith("_add_tags_from_the_console.json", written, StringComparison.Ordinal);
        Assert.Equal("Add tags from the console!", JsonNode.Parse(System.IO.File.ReadAllText(written))!["description"]!.GetValue<string>());

        Assert.Equal(0, await _cli.RunAsync("plan", "--check"));
        Assert.Equal(0, await _cli.RunAsync("db", "pull"));
        Assert.Single(Directory.GetFiles(_cli.MigrationsFolder));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("apply")]
    [InlineData("pull")]
    [InlineData("db", "pull")]
    public async Task The_config_commands_exist_with_help(params string[] path)
    {
        // cli/commands.yaml lists operations only, and these call no operation of their own, so the tree is pinned here.
        Assert.Equal(0, await _cli.RunAsync([.. path, "--help"]));
        Assert.Contains("Usage:", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_file_is_cli_file_not_found_and_a_bad_file_lists_its_problems()
    {
        _cli.SignIn();
        _cli.Link();
        Assert.Equal(5, await _cli.RunAsync("plan", "--json"));
        Assert.Equal("cli.file_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        File("""{ "version": 1, "storage": { "buckets": { "A": {} } }, "extra": 1 }""");
        Assert.Equal(2, await _cli.RunAsync("apply", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.orvano_json_invalid", error["code"]!.GetValue<string>());
        Assert.Equal(2, error["errors"]!.AsArray().Count);
        Assert.Empty(_cli.Api.Requests);
    }
}
