using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>
/// The edges of spec 0075 the command tests leave out: migration file descriptions and pairing (AC-23), <c>db pull</c>
/// names (AC-24), the cross file confirmation in apply (AC-15), a missing function source (AC-20), an empty plan (AC-13),
/// the webhook signing secret (AC-18) and a dry run pull (AC-25).
/// </summary>
public sealed class ConfigEdgeTests : IDisposable
{
    private const string Applied = "/v1/db/default/migrations?status=applied&limit=200";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private void Start(string file)
    {
        _cli.SignIn();
        _cli.Link();
        File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), file);
    }

    private static IReadOnlyList<JsonElement> Ops(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone())];

    private static MigrationFile FileOf(string name, string body)
    {
        var (operations, set, description) = MigrationFiles.ParseWithDescription(name, Encoding.UTF8.GetBytes(body));
        return new MigrationFile(name, name[..^".json".Length], operations, set, description);
    }

    private static MigrationBody AppliedAs(string id, string? description, string at, string operations = "[]") =>
        JsonSerializer.Deserialize(Answers.Migration(id, "applied", description, appliedAt: at).Replace("\"operations\":[]", $"\"operations\":{operations}", StringComparison.Ordinal),
            CliJsonContext.Default.MigrationBody)!;

    // ---- AC-23: descriptions and pairing ---------------------------------------------------------------------------------

    [Fact]
    public void A_file_pairs_by_its_description_field_else_its_name_and_the_kth_with_the_kth()
    {
        var files = new[]
        {
            FileOf("20261201000000_one.json", """{"description":"Add tags","operations":[{"type":"create_table","table":"a"}]}"""),
            FileOf("20261202000000_two.json", """{"description":"Add tags","operations":[{"type":"create_table","table":"b"}]}"""),
            FileOf("20261203000000_three.json", """{"operations":[{"type":"create_table","table":"c"}]}"""),
        };
        var first = AppliedAs("mig_1", "Add tags", "2026-12-08T10:00:00Z");
        var second = AppliedAs("mig_2", "Add tags", "2026-12-08T11:00:00Z");
        var third = AppliedAs("mig_3", "20261203000000_three", "2026-12-08T12:00:00Z");

        var (states, remote) = MigrationFiles.Match(files, [second, third, first]);

        Assert.Equal(["mig_1", "mig_2", "mig_3"], states.Select(s => s.Applied!.Id));
        Assert.Empty(remote);
        Assert.Equal("Add tags", files[0].Description);
        Assert.Equal("20261203000000_three", files[2].Description);
    }

    [Fact]
    public void A_null_description_pairs_only_with_a_null_description_and_the_same_operations_nulls_aside()
    {
        var file = FileOf("20261201000000_pulled.json", """{"description":null,"operations":[{"type":"create_table","table":"a"}]}""");
        var other = AppliedAs("mig_x", null, "2026-12-08T10:00:00Z", """[{"type":"create_table","table":"b"}]""");
        var same = AppliedAs("mig_y", null, "2026-12-08T11:00:00Z", """[{"type":"create_table","table":"a","comment":null}]""");
        var named = AppliedAs("mig_z", "20261201000000_pulled", "2026-12-08T12:00:00Z", """[{"type":"create_table","table":"a"}]""");

        var (states, remote) = MigrationFiles.Match([file], [other, same, named]);

        Assert.Equal("mig_y", Assert.Single(states).Applied!.Id);
        Assert.Equal(["mig_x", "mig_z"], remote.Select(m => m.Id));
    }

    [Theory]
    [InlineData("""{"description":"","operations":[{"type":"create_table","table":"a"}]}""")]
    [InlineData("""{"description":7,"operations":[{"type":"create_table","table":"a"}]}""")]
    [InlineData("""{"description":"x","operations":[],"extra":1}""")]
    public void A_bad_description_or_an_unknown_member_is_refused(string body)
    {
        var problem = Assert.Throws<CliException>(() => MigrationFiles.ParseWithDescription("20261201000000_a.json", Encoding.UTF8.GetBytes(body)));
        Assert.Equal("cli.migration_file_invalid", problem.Code);
    }

    [Fact]
    public void A_description_of_201_characters_is_refused_and_200_is_kept()
    {
        var ok = $$"""{"description":"{{new string('a', 200)}}","operations":[{"type":"create_table","table":"a"}]}""";
        Assert.Equal(200, MigrationFiles.ParseWithDescription("20261201000000_a.json", Encoding.UTF8.GetBytes(ok)).Description!.Length);
        var tooLong = ok.Replace(new string('a', 200), new string('a', 201), StringComparison.Ordinal);
        Assert.Throws<CliException>(() => MigrationFiles.ParseWithDescription("20261201000000_a.json", Encoding.UTF8.GetBytes(tooLong)));
    }

    // ---- AC-24: db pull names --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Add tags from the console!", "add_tags_from_the_console")]
    [InlineData("  ÜBER  große   Tabelle ", "ber_gro_e_tabelle")]
    [InlineData("20261214080000_notes", "notes")]
    [InlineData("!!!", "pulled")]
    [InlineData("", "pulled")]
    [InlineData(null, "pulled")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa b c", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void The_slug_is_lowercase_letters_and_digits_cut_to_40(string? description, string slug) =>
        Assert.Equal(slug, Commands.Db.DbPullCommand.Slug(description));

    [Fact]
    public async Task Db_pull_names_files_in_applied_order_moves_a_shared_second_and_numbers_a_taken_name()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.WriteMigration("20261208100000_tags.json", """{"description":"Old","operations":[{"type":"create_table","table":"old"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(
            Answers.Migration("mig_1", "applied", "Old", 1, appliedAt: "2026-12-08T09:00:00Z"),
            Answers.Migration("mig_2", "applied", "Tags", 2, appliedAt: "2026-12-08T10:00:00.100Z"),
            Answers.Migration("mig_3", "applied", "Tags", 3, appliedAt: "2026-12-08T10:00:00.900Z"),
            Answers.Migration("mig_4", "applied", null, 4, appliedAt: "2026-12-08T11:00:00Z"),
            Answers.Migration("mig_5", "applied", "20261208120000_posts", 5, appliedAt: "2026-12-08T12:00:00Z")));

        Assert.Equal(0, await _cli.RunAsync("db", "pull", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Single(Directory.GetFiles(_cli.MigrationsFolder));

        Assert.Equal(0, await _cli.RunAsync("db", "pull", "--json"));
        Assert.Equal(["20261208100000_tags_2.json", "20261208100001_tags.json", "20261208110000_pulled.json", "20261208120000_posts.json"],
            _cli.OutJson["written"]!.AsArray().Select(w => w!["file"]!.GetValue<string>()));

        JsonNode Read(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(_cli.MigrationsFolder, name)))!;
        Assert.Equal("Tags", Read("20261208100000_tags_2.json")["description"]!.GetValue<string>());
        Assert.Null(Read("20261208110000_pulled.json")["description"]);
        Assert.True(Read("20261208110000_pulled.json").AsObject().ContainsKey("description"));
        Assert.False(Read("20261208120000_posts.json").AsObject().ContainsKey("description"));

        // Every applied migration now pairs with a file, so status shows none remote only and a second pull writes nothing.
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":5,"tables":[]}""");
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "status", "--json"));
        Assert.Empty(_cli.OutJson["remote_only"]!.AsArray());
        Assert.Equal(0, await _cli.RunAsync("db", "pull", "--json"));
        Assert.Empty(_cli.OutJson["written"]!.AsArray());
    }

    [Fact]
    public async Task Db_pull_keeps_a_json_default_as_it_is_and_drops_every_other_null_member()
    {
        _cli.SignIn();
        _cli.Link();
        const string Operations = """[{"type":"add_column","table":"users","column":"settings","column_type":"json","default":{"theme":null,"list":[{"a":null}],"size":1},"unique":null},{"type":"add_column","table":"users","column":"name","column_type":"text","default":null}]""";
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(
            Answers.Migration("mig_1", "applied", "Settings", 1).Replace("\"operations\":[]", $"\"operations\":{Operations}", StringComparison.Ordinal)));

        Assert.Equal(0, await _cli.RunAsync("db", "pull", "--json"));

        var written = JsonNode.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(_cli.MigrationsFolder))))!["operations"]!;
        Assert.Equal("""{"theme":null,"list":[{"a":null}],"size":1}""", written[0]!["default"]!.ToJsonString());
        Assert.False(written[0]!.AsObject().ContainsKey("unique"));
        Assert.False(written[1]!.AsObject().ContainsKey("default"));
    }

    [Fact]
    public void A_null_member_inside_a_default_is_part_of_it_when_operations_are_compared()
    {
        var with = Ops("""[{"type":"add_column","table":"users","column":"settings","column_type":"json","default":{"theme":null,"size":1}}]""");
        var without = Ops("""[{"type":"add_column","table":"users","column":"settings","column_type":"json","default":{"size":1}}]""");

        Assert.False(MigrationFiles.SameOperations(with, without));
        Assert.True(MigrationFiles.SameOperations(with, Ops("""[{"type":"add_column","unique":null,"table":"users","column":"settings","column_type":"json","default":{"theme":null,"size":1}}]""")));
    }

    // ---- AC-15: apply confirms a drop of a table an earlier file of the run creates --------------------------------------

    [Fact]
    public async Task Apply_confirms_without_asking_a_drop_of_a_table_an_earlier_pending_file_creates()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261201000000_make.json", """{"operations":[{"type":"create_table","table":"scratch"}]}""");
        _cli.WriteMigration("20261202000000_drop.json", """{"operations":[{"type":"drop_table","table":"scratch"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations",
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check")), ("Orvano-Dry-Run", "true")),
            _ => Json(201, Answers.Migration("mig_1", "planned", "20261201000000_make")),
            _ => Json(201, Answers.Migration("mig_2", "planned", "20261202000000_drop", confirm: """["scratch"]""")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_1/apply", 200, Answers.Migration("mig_1", "applied", "20261201000000_make", 1));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_2/apply", 200, Answers.Migration("mig_2", "applied", "20261202000000_drop", 2));

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--json"));

        Assert.Equal(["scratch"], _cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_2/apply")[0].Json!["confirm"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(2, _cli.OutJson["migrations"]!.AsArray().Count);
    }

    [Fact]
    public async Task Apply_still_asks_for_a_drop_of_a_table_the_project_already_has()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261202000000_drop.json", """{"operations":[{"type":"drop_table","table":"posts"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations",
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check", confirm: """["posts"]""")), ("Orvano-Dry-Run", "true")));

        Assert.Equal(8, await _cli.RunAsync("apply", "--yes", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.confirmation_required", error["code"]!.GetValue<string>());
        Assert.Contains("--confirm posts", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Post && r.Header("Orvano-Dry-Run") is null);
    }

    [Fact]
    public async Task The_plan_hashes_the_bytes_it_read_when_a_file_changes_meanwhile()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        const string Reviewed = """{"operations":[{"type":"create_table","table":"notes"}]}""";
        var changed = _cli.WriteMigration("20261201000000_notes.json", Reviewed);
        var gone = _cli.WriteMigration("20261202000000_tags.json", """{"operations":[{"type":"create_table","table":"tags"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, _ =>
        {
            File.WriteAllText(changed, """{"operations":[{"type":"drop_table","table":"users"}]}""");
            File.Delete(gone);
            return Json(200, Answers.Page());
        });
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations",
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check")), ("Orvano-Dry-Run", "true")));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));

        var pending = _cli.OutJson["migrations"]!["pending"]!.AsArray();
        Assert.Equal(2, pending.Count);
        Assert.Contains("notes", pending[0]!["changes"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Reviewed))), pending[0]!["sha256"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_checked_plan_with_no_sql_is_shown_as_checked()
    {
        Start("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261201000000_bucket.json", """{"operations":[{"type":"alter_column","table":"users","column":"photo","bucket":"photos"}]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations",
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "check", sql: "[]")), ("Orvano-Dry-Run", "true")));

        Assert.Equal(0, await _cli.RunAsync("plan", "--json"));
        Assert.True(_cli.OutJson["migrations"]!["checked"]!.GetValue<bool>());
        Assert.Equal(0, _cli.OutJson["migrations"]!["sql"]!.GetValue<int>());
        Assert.Equal(0, await _cli.RunAsync("plan"));
        Assert.Contains("    Checked: 0 SQL statements.\n", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("is checked when it is applied", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--dry-run"));
        Assert.Contains("SQL: none, since these changes need no statement.\n", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("500 operations", _cli.Out, StringComparison.Ordinal);
    }

    // ---- AC-13, AC-18, AC-20, AC-25 --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_plan_with_nothing_to_do_says_so_and_exits_0()
    {
        Start("""{ "version": 1, "realtime": { "rooms": { "chat": { "join": ["users"] } } } }""");
        _cli.Api.On(HttpMethod.Get, "/v1/realtime/room_rules?limit=100", 200,
            """{"data":[{"prefix":"chat","join":["users"],"send":["users"],"created_at":"x","updated_at":"x"}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes"));

        Assert.Contains("Nothing to apply.", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method != HttpMethod.Get);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deploy_counts_only_when_its_deployment_is_active(bool? active)
    {
        Start("""{ "version": 1, "functions": { "hello": { "source": "functions/hello" } } }""");
        Directory.CreateDirectory(Path.Combine(_cli.Work, "functions", "hello"));
        File.WriteAllText(Path.Combine(_cli.Work, "functions", "hello", "index.js"), "export default () => new Response('hi');");
        const string Hello = """{"id":"fnc_01jf0000000000000000000000","name":"hello","runtime":"node22","created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z","latest_build":null,"timeout_ms":30000,"memory_mb":512,"concurrency":2,"invoke":[],"active_deployment":null}""";
        string Build(string status) => $$"""
            {"id":"bld_1","function":"hello","runtime":"node22","base_image":"i","base_image_id":null,"status":"{{status}}","failure":null,"source_bytes":1,"source_sha256":"00",
             "log_lines":0,"log_truncated":false,"created_at":"2026-12-10T12:00:00Z","started_at":null,"finished_at":null,"duration_ms":null,"deploy":true,
             "deployment_id":{{(active is null || status == "queued" ? "null" : "\"dpl_1\"")}}}
            """;
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=100", 200, $$"""{"data":[{{Hello}}],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/triggers", 200, """{"data":[],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds?deploy=true", 201, Build("queued"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/builds/bld_1/logs?after=0&limit=1000&wait=25", 200, """{"lines":[],"next_after":0,"done":true,"truncated":false}""");
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/builds/bld_1", 200, Build("succeeded"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments/dpl_1", 200,
            $$"""{"id":"dpl_1","function":"hello","build_id":"bld_1","runtime":"node22","base_image":"i","active":{{(active == true ? "true" : "false")}},"created_at":"2026-12-10T12:00:00Z","activated_at":null}""");

        var code = await _cli.RunAsync("apply", "--deploy", "--yes", "--json");

        if (active == true)
        {
            Assert.Equal(0, code);
            Assert.Single(_cli.OutJson["applied"]!.AsArray());
            return;
        }

        Assert.Equal(1, code);
        Assert.Equal("cli.deploy_not_active", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_missing_source_folder_stops_before_any_change()
    {
        Start("""{ "version": 1, "functions": { "hello": { "runtime": "node22", "source": "functions/hello" } } }""");
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=100", 200, """{"data":[],"next_cursor":null}""");

        Assert.Equal(5, await _cli.RunAsync("apply", "--yes", "--json"));

        Assert.Equal("cli.file_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("functions/hello", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task A_created_webhook_signing_secret_is_never_printed()
    {
        const string Secret = "whsec_c2lnbmluZy1zZWNyZXQtMDA3NS1uZXZlci1zaG93bg==";
        Start("""{ "version": 1, "webhooks": [ { "url": "https://hooks.example.com/orvano", "events": ["user.created"] } ] }""");
        _cli.Api.On(HttpMethod.Get, "/v1/webhooks?limit=100", 200, """{"data":[],"next_cursor":null}""");
        var hook = $$"""{"id":"whk_01jf0000000000000000000001","url":"https://hooks.example.com/orvano","events":["user.created"],"description":null,"enabled":true,"secret":"{{Secret}}"}""";
        _cli.Api.On(HttpMethod.Post, "/v1/webhooks", 201, hook);

        Assert.Equal(0, await _cli.RunAsync("apply", "--yes"));
        Assert.Contains("Webhook whk_01jf0000000000000000000001 was created with a new signing secret. Run orvano webhooks rotate-secret", _cli.Out + _cli.Error,
            StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("apply", "--yes", "--json"));

        Assert.DoesNotContain(Secret, _cli.Out + _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("whsec_", string.Join('\n', Directory.EnumerateFiles(_cli.Work, "*", SearchOption.AllDirectories).Select(File.ReadAllText)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_pull_prints_the_document_and_writes_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        const string None = """{"data":[],"next_cursor":null}""";
        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", 200, """{"password":true,"magic_link":false,"passcode":false,"sign_up":true}""");
        _cli.Api.On(HttpMethod.Get, "/v1/auth/security_settings", 200,
            """{"limits":{},"sign_in_lock":{"max_failures":5,"window_seconds":900},"password_min_length":{"value":8,"default":true},"breached_password_check":{"value":true,"default":true}}""");
        foreach (var path in new[] { "/v1/oauth_providers", "/v1/platforms", "/v1/realtime/room_rules", "/v1/email/topics", "/v1/email/templates", "/v1/functions", "/v1/secrets", "/v1/webhooks" })
        {
            _cli.Api.On(HttpMethod.Get, path + "?limit=100", 200, None);
        }

        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets?limit=100", 200,
            """{"data":[{"id":"bkt_01jf0000000000000000000001","name":"docs","public":false,"max_file_size":1,"allowed_mime_types":[],"rules":{"read":[],"create":[],"update":[],"delete":[]}}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("pull", "--dry-run"));

        Assert.Contains("\"docs\"", _cli.Out, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_cli.Work, "orvano.json")));
        Assert.False(Directory.Exists(_cli.MigrationsFolder) && Directory.EnumerateFiles(_cli.MigrationsFolder).Any());
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method != HttpMethod.Get);
    }
}
