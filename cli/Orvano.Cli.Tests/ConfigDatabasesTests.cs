using System.Text.Json.Nodes;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>
/// The <c>databases</c> section and each database's migration folder in <c>orvano plan</c>, <c>apply</c> and
/// <c>pull</c> (spec 0094, AC-23).
/// </summary>
public sealed class ConfigDatabasesTests : IDisposable
{
    private const string DefaultApplied = "/v1/db/default/migrations?status=applied&limit=200";
    private const string AnalyticsApplied = "/v1/db/analytics/migrations?status=applied&limit=200";
    private const string Approval = """{"pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private void Start(string file)
    {
        _cli.SignIn();
        _cli.Link();
        File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), file);
    }

    private void WriteMigration(string database, string file, string json)
    {
        var folder = Path.Combine(_cli.MigrationsFolder, database);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, file), json);
    }

    private static bool DryRun(Sent sent) => sent.Header("Orvano-Dry-Run") is not null;

    // Every change sent for real, in order: no read, no dry run.
    private IReadOnlyList<string> Changes() =>
        [.. _cli.Api.Requests.Where(r => r.Method != HttpMethod.Get && !DryRun(r)).Select(r => $"{r.Method} {r.Path}")];

    private static string Bucket(string name) =>
        $$"""{"id":"bkt_01jf00000000000000000000{{name.Length:00}}","name":"{{name}}","public":false,"max_file_size":52428800,"allowed_mime_types":[],"rules":{"read":[],"create":[],"update":[],"delete":[]},"created_at":"x","updated_at":"x"}""";

    // A migration route that checks by dry run and then plans for real.
    private void Migrations(string database, string id, string description)
    {
        _cli.Api.On(HttpMethod.Post, $"/v1/db/{database}/migrations", s => DryRun(s)
            ? Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check")), ("Orvano-Dry-Run", "true"))
            : Json(201, Answers.Migration(id, "planned", description)));
        _cli.Api.On(HttpMethod.Post, $"/v1/db/{database}/migrations/{id}/apply", 200, Answers.Migration(id, "applied", description, 1));
    }

    [Fact]
    public async Task Apply_creates_a_database_first_then_runs_default_then_its_migrations()
    {
        Start("""{ "version": 1, "databases": [ { "name": "analytics" } ], "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261201000000_notes.json", """{"operations":[{"type":"create_table","table":"notes"}]}""");
        WriteMigration("analytics", "20261201000000_events.json", """{"operations":[{"type":"create_table","table":"events"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, DefaultApplied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/db/databases", s => DryRun(s)
            ? Json(200, Answers.DryRun(Answers.Database("analytics")))
            : Json(201, Answers.Database("analytics")));
        Migrations("default", "mig_d", "20261201000000_notes");
        Migrations("analytics", "mig_a", "20261201000000_events");

        Assert.Equal(0, await _cli.RunAsync("plan"));
        Assert.Contains("  + databases analytics\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("    20261201000000_notes.json (1 operation)\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("    analytics/20261201000000_events.json (1 operation)\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Each file in analytics is checked when it is applied, after the database is created.", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var plan = _cli.OutJson;
        var create = Assert.Single(plan["changes"]!.AsArray())!;
        Assert.Equal("databases", create["section"]!.GetValue<string>());
        Assert.Equal("create", create["action"]!.GetValue<string>());
        Assert.True(create["checked"]!.GetValue<bool>());
        Assert.Equal(["default", "analytics"], plan["migrations"]!["pending"]!.AsArray().Select(p => p!["database"]!.GetValue<string>()));
        Assert.Equal("""{"name":"analytics"}""", _cli.Api.To(HttpMethod.Post, "/v1/db/databases")[0].Body);

        // A database that does not exist yet is never checked before the apply.
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.StartsWith("/v1/db/analytics/", StringComparison.Ordinal));
        Assert.Empty(Changes());

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal(
            [
                "POST /v1/db/databases",
                "POST /v1/db/default/migrations", "POST /v1/db/default/migrations/mig_d/apply",
                "POST /v1/db/analytics/migrations", "POST /v1/db/analytics/migrations/mig_a/apply",
            ],
            Changes());
        Assert.Equal(["20261201000000_notes.json", "analytics/20261201000000_events.json"],
            _cli.OutJson["migrations"]!.AsArray().Select(m => m!["file"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_database_delete_runs_after_every_other_delete_and_needs_its_name_confirmed()
    {
        Start("""{ "version": 1, "storage": { "buckets": {} }, "databases": [] }""");
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=100", 200, Answers.Page(Bucket("old")));
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("archive"));
        _cli.Api.On(HttpMethod.Delete, "/v1/storage/buckets/old", s => DryRun(s) ? Json(200, Answers.DryRun("null", 204)) : Empty(204));
        _cli.Api.On(HttpMethod.Delete, "/v1/db/databases/archive?confirm=archive", s => DryRun(s) ? Json(200, Answers.DryRun("null", 204)) : Empty(204));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var changes = _cli.OutJson["changes"]!.AsArray();
        Assert.Equal(["storage.buckets old", "databases archive"], changes.Select(c => $"{c!["section"]} {c["key"]}"));
        Assert.Equal("database:archive", changes[1]!["confirm"]!.GetValue<string>());
        Assert.True(changes[1]!["checked"]!.GetValue<bool>());

        Assert.Equal(8, await _cli.RunAsync("apply", "--yes", "--confirm", "bucket:old", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.confirmation_required", error["code"]!.GetValue<string>());
        Assert.Contains("--confirm database:archive", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(Changes());

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--confirm", "bucket:old", "--confirm", "database:archive", "--json"));
        Assert.Equal(["DELETE /v1/storage/buckets/old", "DELETE /v1/db/databases/archive?confirm=archive"], Changes());
    }

    [Fact]
    public async Task An_agent_creates_a_database_itself_and_asks_approval_to_delete_one()
    {
        _cli.SignInAgent();
        File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), """{ "version": 1, "databases": [ { "name": "analytics" }, { "name": "search", "type": "postgres" } ] }""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("analytics", "old"));
        _cli.Api.On(HttpMethod.Post, "/v1/db/databases", s => DryRun(s)
            ? Json(200, Answers.DryRun(Answers.Database("search")))
            : Json(201, Answers.Database("search")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/databases/old/request_delete", _ => Json(200, Approval));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var who = _cli.OutJson["changes"]!.AsArray().ToDictionary(c => $"{c!["key"]} {c["action"]}", c => c!["who"]!.GetValue<string>());
        Assert.Equal("you", who["search create"]);
        Assert.Equal("approval", who["old request_delete"]);
        Assert.Equal("""{"name":"search","type":"postgres"}""", _cli.Api.To(HttpMethod.Post, "/v1/db/databases")[0].Body);

        Assert.Equal(10, await _cli.RunAsync("apply", "--yes", "--confirm", "database:old", "--reason", "Not used any more", "--json"));
        Assert.Equal("cli.approval_pending", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(["POST /v1/db/databases", "POST /v1/db/databases/old/request_delete"], Changes());
        Assert.Equal("Not used any more", _cli.Api.To(HttpMethod.Post, "/v1/db/databases/old/request_delete").Single().Json!["reason"]!.GetValue<string>());
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Delete);
        Assert.Equal("apr_01jf0000000000000000000000", JsonNode.Parse(_cli.Out)!["approvals"]![0]!["approval_id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Bad-Name")]
    public async Task A_default_or_badly_named_migrations_subfolder_is_refused_before_anything_is_sent(string folder)
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        WriteMigration(folder, "20261201000000_a.json", """{"operations":[{"type":"create_table","table":"a"}]}""");

        Assert.Equal(2, await _cli.RunAsync("plan", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.orvano_json_invalid", error["code"]!.GetValue<string>());
        Assert.Equal($"orvano/migrations/{folder}", Assert.Single(error["errors"]!.AsArray())!["field"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_subfolder_that_names_no_database_the_project_has_or_the_plan_creates_is_refused()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        WriteMigration("ghost", "20261201000000_a.json", """{"operations":[{"type":"create_table","table":"a"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, DefaultApplied, 200, Answers.Page());

        Assert.Equal(2, await _cli.RunAsync("apply", "--yes", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.orvano_json_invalid", error["code"]!.GetValue<string>());
        var problem = Assert.Single(error["errors"]!.AsArray())!;
        Assert.Equal("orvano/migrations/ghost", problem["field"]!.GetValue<string>());
        Assert.Contains("databases", problem["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task Another_database_s_migration_with_no_file_stops_apply_and_names_the_database()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("analytics"));
        _cli.Api.On(HttpMethod.Get, DefaultApplied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, AnalyticsApplied, 200, Answers.Page(Answers.Migration("mig_01jf8k2m4q0000000000000001", "applied", "Add events", version: 1)));

        Assert.Equal(0, await _cli.RunAsync("plan"));
        Assert.Contains("Not in your files: migration mig_01jf8k2m4q0000000000000001 in analytics (Add events). Run orvano db pull --database analytics",
            _cli.Out, StringComparison.Ordinal);

        Assert.Equal(7, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal("cli.migrations_not_in_files", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pull_writes_the_databases_section_and_each_database_s_migrations_into_its_folder()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", 200, """{"password":true,"magic_link":false,"passcode":false,"sign_up":true}""");
        _cli.Api.On(HttpMethod.Get, "/v1/auth/security_settings", 200, """{"limits":{},"sign_in_lock":{"max_failures":5,"window_seconds":900},"password_min_length":{"value":8,"default":true},"breached_password_check":{"value":true,"default":true}}""");
        foreach (var path in new[]
        {
            "/v1/oauth_providers?limit=100", "/v1/platforms?limit=100", "/v1/storage/buckets?limit=100", "/v1/realtime/room_rules?limit=100",
            "/v1/email/topics?limit=100", "/v1/email/templates?limit=100", "/v1/functions?limit=100", "/v1/secrets?limit=100", "/v1/webhooks?limit=100",
        })
        {
            _cli.Api.On(HttpMethod.Get, path, 200, Answers.Page());
        }

        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("search", "analytics"));
        _cli.Api.On(HttpMethod.Get, DefaultApplied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, AnalyticsApplied, 200, Answers.Page(Answers.Migration("mig_a", "applied", "Add events", version: 1)));
        _cli.Api.On(HttpMethod.Get, "/v1/db/search/migrations?status=applied&limit=200", 200, Answers.Page());

        Assert.Equal(0, await _cli.RunAsync("pull", "--json"));
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(_cli.Work, "orvano.json")))!;
        Assert.Equal("""[{"name":"analytics","type":"postgres"},{"name":"search","type":"postgres"}]""", file["databases"]!.ToJsonString());
        Assert.Equal("analytics/20261208100000_add_events.json", Assert.Single(_cli.OutJson["migrations"]!["written"]!.AsArray())!["file"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_cli.MigrationsFolder, "analytics", "20261208100000_add_events.json")));
        Assert.Empty(Directory.GetFiles(_cli.MigrationsFolder));

        // What pull wrote plans clean: the folder pairs with the history and default needs no listing.
        Assert.Equal(0, await _cli.RunAsync("plan", "--check"));
    }

    [Fact]
    public async Task Listing_default_changes_nothing_and_an_unlisted_database_is_deleted()
    {
        Start("""{ "version": 1, "databases": [ { "name": "default", "type": "postgres" } ] }""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());

        Assert.Equal(0, await _cli.RunAsync("plan", "--check"));
        Assert.Contains("No changes. The project matches your files.", _cli.Out, StringComparison.Ordinal);

        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("analytics"));
        _cli.Api.On(HttpMethod.Delete, "/v1/db/databases/analytics?confirm=analytics", 200, Answers.DryRun("null", 204));
        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        var change = Assert.Single(_cli.OutJson["changes"]!.AsArray())!;
        Assert.Equal("delete analytics", $"{change["action"]} {change["key"]}");
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.Contains("databases/default", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_database_deleted_between_plan_and_apply_stops_apply_and_runs_no_later_step()
    {
        Start("""{ "version": 1, "databases": [ { "name": "analytics" } ], "database": { "migrations": "orvano/migrations" }, "realtime": { "rooms": { "chat": { "join": ["users"] } } } }""");
        WriteMigration("analytics", "20261201000000_events.json", """{"operations":[{"type":"create_table","table":"events"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases("analytics"));
        _cli.Api.On(HttpMethod.Get, DefaultApplied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, AnalyticsApplied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=100", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/realtime/room_rules", s => DryRun(s)
            ? Json(200, Answers.DryRun("""{"prefix":"chat","join":["users"],"send":["users"],"created_at":"x","updated_at":"x"}"""))
            : Json(201, """{"prefix":"chat","join":["users"],"send":["users"],"created_at":"x","updated_at":"x"}"""));
        _cli.Api.On(HttpMethod.Post, "/v1/db/analytics/migrations", s => DryRun(s)
            ? Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check")), ("Orvano-Dry-Run", "true"))
            : Problem(404, "db.database_not_found", "No database analytics."));

        Assert.Equal(5, await _cli.RunAsync("apply", "--yes"));
        Assert.Contains("db.database_not_found", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Not done: create realtime.rooms chat.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(["POST /v1/db/analytics/migrations"], Changes());

        Assert.Equal(5, await _cli.RunAsync("apply", "--yes", "--json"));
        Assert.Equal("[]", _cli.ErrorJson["error"]!["applied"]!.ToJsonString());
        Assert.Equal(["analytics/20261201000000_events.json", "chat"],
            _cli.ErrorJson["error"]!["left"]!.AsArray().Select(l => (l!["file"] ?? l["key"])!.GetValue<string>()));
    }
}
