using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano db migrate new|status|up</c> (AC-15 to AC-17).</summary>
public sealed class MigrateTests : IDisposable
{
    private const string Applied = "/v1/db/default/migrations?status=applied&limit=200";
    private const string Plan = "/v1/db/default/migrations";
    private const string CreatePosts = """{"operations":[{"type":"create_table","table":"posts","columns":[{"name":"title","type":"text"}]}]}""";
    private const string DropOld = """{"operations":[{"type":"drop_table","table":"old"},{"type":"drop_column","table":"users","column":"nickname"}]}""";

    private readonly TestCli _cli = new();

    public MigrateTests()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":7,"tables":[]}""");
    }

    public void Dispose() => _cli.Dispose();

    // ---- new ----

    [Fact]
    public async Task New_writes_an_empty_file_named_by_the_utc_time()
    {
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "new", "add_posts", "--json"));

        var path = Path.Combine(_cli.MigrationsFolder, "20261208120000_add_posts.json");
        Assert.Equal(path, _cli.OutJson["path"]!.GetValue<string>());
        Assert.Equal("add_posts", _cli.OutJson["name"]!.GetValue<string>());
        Assert.Empty(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["operations"]!.AsArray());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task New_refuses_an_existing_file_and_a_bad_name()
    {
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "new", "add_posts"));
        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "new", "add_posts", "--json"));
        Assert.Equal("cli.migration_exists", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "new", "Add-Posts", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task New_dry_run_prints_the_path_and_writes_nothing()
    {
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "new", "add_posts", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(Directory.Exists(_cli.MigrationsFolder));
    }

    // A full disk: the write fails after the file exists. Nothing half written stays to stop a later migrate up.
    [Fact]
    public void A_write_that_fails_is_write_failed_and_leaves_no_file()
    {
        Directory.CreateDirectory(_cli.MigrationsFolder);
        var path = Path.Combine(_cli.MigrationsFolder, "20261208120000_add_posts.json");

        var error = Assert.Throws<Core.CliException>(() => Commands.Db.MigrateNewCommand.Write(path, stream =>
        {
            stream.WriteByte((byte)'{');
            stream.Flush();
            throw new IOException("No space left on device");
        }));

        Assert.Equal("cli.write_failed", error.Code);
        Assert.Contains("No space left", error.Detail, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_cli.MigrationsFolder));
    }

    [Fact]
    public void A_write_never_replaces_a_file_that_appeared_meanwhile()
    {
        var path = _cli.WriteMigration("20261208120000_add_posts.json", "mine");

        var error = Assert.Throws<Core.CliException>(() => Commands.Db.MigrateNewCommand.Write(path, stream => stream.WriteByte((byte)'{')));

        Assert.Equal("cli.migration_exists", error.Code);
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFileSystemEntries(_cli.MigrationsFolder));
    }

    // ---- status ----

    [Fact]
    public async Task Status_matches_files_by_description_and_flags_out_of_order_and_remote_only()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", CreatePosts);
        _cli.WriteMigration("20261203000000_c.json", CreatePosts);
        _cli.WriteMigration("notes.txt", "ignored");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(
            Answers.Migration("mig_c", "applied", "20261203000000_c", 3, appliedAt: "2026-12-08T10:00:00Z"),
            Answers.Migration("mig_a2", "applied", "20261201000000_a", 2, appliedAt: "2026-12-08T09:00:00Z"),
            Answers.Migration("mig_a1", "applied", "20261201000000_a", 1, appliedAt: "2026-12-08T08:00:00Z"),
            Answers.Migration("mig_x", "applied", null, 4, appliedAt: "2026-12-08T11:00:00Z")));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "status", "--json"));

        var result = _cli.OutJson;
        Assert.Equal(7, result["schema_version"]!.GetValue<long>());
        Assert.Equal(1, result["pending"]!.GetValue<int>());
        var files = result["migrations"]!.AsArray();
        Assert.Equal(["20261201000000_a.json", "20261202000000_b.json", "20261203000000_c.json"], files.Select(f => f!["file"]!.GetValue<string>()));
        Assert.Equal("mig_a1", files[0]!["migration_id"]!.GetValue<string>());
        Assert.Equal("pending", files[1]!["state"]!.GetValue<string>());
        Assert.True(files[1]!["out_of_order"]!.GetValue<bool>());
        Assert.Equal(["mig_a2", "mig_x"], result["remote_only"]!.AsArray().Select(r => r!["migration_id"]!.GetValue<string>()));
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));
    }

    [Theory]
    [InlineData("2026_bad.json", CreatePosts)]
    [InlineData("20261201000000_Bad.json", CreatePosts)]
    [InlineData("20261201000000_a.json", "[]")]
    [InlineData("20261201000000_a.json", """{"operations":[],"extra":1}""")]
    [InlineData("20261201000000_a.json", """{"operations":[1]}""")]
    [InlineData("20261201000000_a.json", "{nope")]
    public async Task A_broken_file_is_named_before_any_call(string file, string json)
    {
        _cli.WriteMigration(file, json);

        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "status", "--json"));

        Assert.Equal("cli.migration_file_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(file, _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_file_with_more_than_500_operations_is_refused()
    {
        var operations = string.Join(",", Enumerable.Range(0, 501).Select(i => $$"""{"type":"drop_index","table":"t","index":"i{{i}}"}"""));
        _cli.WriteMigration("20261201000000_big.json", $$"""{"operations":[{{operations}}]}""");

        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "status"));

        Assert.Contains("501 operations", _cli.Error, StringComparison.Ordinal);
    }

    // ---- up ----

    [Fact]
    public async Task Up_checks_then_plans_and_applies_each_pending_file_in_order()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(Answers.Migration("mig_a", "applied", "20261201000000_a", 1)));
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", "orvano db migrate up check")), ("Orvano-Dry-Run", "true")),
            _ => Json(201, Answers.Migration("mig_b", "planned", "20261202000000_b")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_b/apply", 200, Answers.Migration("mig_b", "applied", "20261202000000_b", 2));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes", "--json"));

        var plans = _cli.Api.To(HttpMethod.Post, Plan);
        Assert.Equal("true", plans[0].Header("Orvano-Dry-Run"));
        Assert.Null(plans[0].Header("Idempotency-Key"));
        Assert.Equal("orvano db migrate up check", plans[0].Json!["description"]!.GetValue<string>());
        Assert.Null(plans[1].Header("Orvano-Dry-Run"));
        Assert.NotNull(plans[1].Header("Idempotency-Key"));
        Assert.Equal("20261202000000_b", plans[1].Json!["description"]!.GetValue<string>());
        Assert.Equal("create_table", plans[1].Json!["operations"]![0]!["type"]!.GetValue<string>());
        var apply = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_b/apply"));
        Assert.Empty(apply.Json!["confirm"]!.AsArray());
        Assert.All(_cli.Api.Requests, r => Assert.Equal(TestCli.ProjectId, r.Header("Orvano-Project")));

        var result = _cli.OutJson;
        Assert.Equal(7, result["schema_version"]!.GetValue<long>());
        var applied = Assert.Single(result["applied"]!.AsArray());
        Assert.Equal("20261202000000_b.json", applied!["file"]!.GetValue<string>());
        Assert.Equal("mig_b", applied["migration_id"]!.GetValue<string>());
        Assert.False(applied["out_of_order"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Up_with_nothing_pending_says_so()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(Answers.Migration("mig_a", "applied", "20261201000000_a", 1)));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes"));

        Assert.Contains("Nothing to apply", _cli.Out, StringComparison.Ordinal);
        Assert.Empty(_cli.Api.To(HttpMethod.Post, Plan));
    }

    [Fact]
    public async Task Up_refuses_an_empty_pending_file_before_planning()
    {
        _cli.WriteMigration("20261201000000_a.json", """{"operations":[]}""");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());

        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "up", "--json"));

        Assert.Contains("add operations or delete the file", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_cli.Api.To(HttpMethod.Post, Plan));
    }

    [Fact]
    public async Task Up_maps_field_errors_back_to_the_file_and_operation()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", """{"operations":[{"type":"add_column","table":"x"},{"type":"add_column","table":"posts","column":"title"}]}""");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan, _ => Problem(422, "db.migration_invalid", "The plan does not fit the current schema.", "Fix every entry in errors.",
            errors: """[{"in":"body","field":"operations[2].column","code":"column_exists","detail":"posts already has title."},{"in":"body","field":"operations[1]","code":"table_not_found","detail":"No x."}]"""));

        Assert.Equal(6, await _cli.RunAsync("db", "migrate", "up"));

        Assert.Contains("Error: The plan does not fit the current schema. (db.migration_invalid)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("  20261202000000_b.json, operation 1, column: column_exists (posts already has title.)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("  20261202000000_b.json, operation 0: table_not_found", _cli.Error, StringComparison.Ordinal);
        Assert.Single(_cli.Api.To(HttpMethod.Post, Plan));
    }

    [Fact]
    public async Task Up_needs_every_drop_confirmed_and_prints_the_exact_command()
    {
        _cli.WriteMigration("20261201000000_drop.json", DropOld);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan, 200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]""")));

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--confirm", "old", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.confirmation_required", error["code"]!.GetValue<string>());
        Assert.Contains("users.nickname", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("Run orvano db migrate up --yes --confirm old --confirm users.nickname", error["hint"]!.GetValue<string>());
        Assert.Single(_cli.Api.To(HttpMethod.Post, Plan));
    }

    [Fact]
    public async Task Up_counts_a_drop_of_a_table_an_earlier_file_creates()
    {
        // In one combined plan the drop is free (the table is new), but the second file's own plan will ask for it.
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", """{"operations":[{"type":"drop_table","table":"posts"}]}""");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan, 200, Answers.DryRun(Answers.Migration("mig_check", "planned", null)));

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--json"));

        Assert.Equal("Run orvano db migrate up --yes --confirm posts", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>());
    }

    [Fact]
    public async Task Up_applies_drops_with_confirm_and_sends_each_plans_confirm()
    {
        _cli.WriteMigration("20261201000000_drop.json", DropOld);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]"""))),
            _ => Json(201, Answers.Migration("mig_d", "planned", "20261201000000_drop", confirm: """["old","users.nickname"]""",
                warnings: """[{"operation":0,"kind":"destructive","target":"old","message":"Drops the table old and every row in it."}]""")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply", 200, Answers.Migration("mig_d", "applied", "20261201000000_drop", 8));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes", "--confirm", "old", "--confirm", "users.nickname"));

        var apply = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply"));
        Assert.Equal(["old", "users.nickname"], apply.Json!["confirm"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Contains("Applied 20261201000000_drop.json as mig_d, version 8.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Applying 20261201000000_drop.json...", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Applied", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Warning: operation 0: Drops the table old", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_asks_for_missing_names_and_before_applying_when_interactive()
    {
        _cli.Terminal = true;
        _cli.Input = "old users.nickname\ny\n";
        _cli.WriteMigration("20261201000000_drop.json", DropOld);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]"""))),
            _ => Json(201, Answers.Migration("mig_d", "planned", "20261201000000_drop", confirm: """["old","users.nickname"]""")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply", 200, Answers.Migration("mig_d", "applied", "20261201000000_drop", 8));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up"));

        Assert.Contains("Type each name to confirm", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Apply these migrations? [y/N]", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_stops_when_you_answer_no()
    {
        _cli.Terminal = true;
        _cli.Input = "n\n";
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan, 200, Answers.DryRun(Answers.Migration("mig_check", "planned", null)));

        Assert.Equal(130, await _cli.RunAsync("db", "migrate", "up"));

        Assert.Single(_cli.Api.To(HttpMethod.Post, Plan));
    }

    [Fact]
    public async Task Up_stops_at_the_first_failure_and_discards_that_plan()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null))),
            _ => Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a")),
            _ => Json(201, Answers.Migration("mig_b", "planned", "20261202000000_b")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_a/apply", 200, Answers.Migration("mig_a", "applied", "20261201000000_a", 1));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_b/apply", _ => Problem(422, "db.migration_failed", "The database refused the migration."));
        _cli.Api.On(HttpMethod.Delete, "/v1/db/default/migrations/mig_b", _ => Empty(204));

        Assert.Equal(1, await _cli.RunAsync("db", "migrate", "up", "--yes"));

        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/db/default/migrations/mig_b"));
        Assert.Contains("Applied before this failure, and still applied: 20261201000000_a.json.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("(db.migration_failed)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Discarded the plan for 20261202000000_b.json.", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_stops_at_a_pending_approval_keeps_the_plan_and_exits_10()
    {
        // Spec 0061, AC-20: an agent token's apply waits for a person; the CLI stops there and discards nothing.
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_drop.json", DropOld);
        _cli.WriteMigration("20261203000000_c.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]"""))),
            _ => Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a")),
            _ => Json(201, Answers.Migration("mig_d", "planned", "20261202000000_drop", confirm: """["old","users.nickname"]""")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_a/apply", 200, Answers.Migration("mig_a", "applied", "20261201000000_a", 1));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply", 200, PendingAnswer("mig_d"));

        Assert.Equal(10, await _cli.RunAsync("db", "migrate", "up", "--yes", "--confirm", "old", "--confirm", "users.nickname", "--reason", "  Drop the old table.  ", "--json"));

        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/db/default/migrations/mig_d"));
        Assert.Equal(3, _cli.Api.To(HttpMethod.Post, Plan).Count);
        Assert.Equal("Drop the old table.", _cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply")[0].Json!["reason"]!.GetValue<string>());
        var error = _cli.ErrorJson;
        Assert.Equal(10, error["exit_code"]!.GetValue<int>());
        Assert.Equal("cli.approval_pending", error["error"]!["code"]!.GetValue<string>());
        Assert.Equal("20261202000000_drop.json waits for a person's approval (apr_01jf8k2m4q0000000000000001).", error["error"]!["detail"]!.GetValue<string>());
        Assert.Contains("approve apr_01jf8k2m4q0000000000000001 in the console", error["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("20261201000000_a.json", Assert.Single(error["error"]!["applied"]!.AsArray())!["file"]!.GetValue<string>());
        var pending = error["error"]!["pending"]!;
        Assert.Equal("20261202000000_drop.json", pending["file"]!.GetValue<string>());
        Assert.Equal("mig_d", pending["migration_id"]!.GetValue<string>());
        Assert.Equal("apr_01jf8k2m4q0000000000000001", pending["pending_approval"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Up_prints_the_pending_approval_and_what_to_do_in_text()
    {
        _cli.WriteMigration("20261202000000_drop.json", DropOld);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]"""))),
            _ => Json(201, Answers.Migration("mig_d", "planned", "20261202000000_drop", confirm: """["old","users.nickname"]""")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply", 200, PendingAnswer("mig_d"));

        Assert.Equal(10, await _cli.RunAsync("db", "migrate", "up", "--yes", "--confirm", "old", "--confirm", "users.nickname"));

        Assert.Contains("pending_approval: apr_01jf8k2m4q0000000000000001", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("A person must approve this in the console (AI, Approvals). Files after it were not applied.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("(cli.approval_pending)", _cli.Error, StringComparison.Ordinal);
        Assert.Null(_cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_d/apply")[0].Json!["reason"]);
    }

    [Fact]
    public async Task Up_refuses_a_reason_over_500_characters_before_any_call()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);

        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "up", "--reason", new string('x', 501), "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    private static string PendingAnswer(string id) =>
        Answers.Migration(id, "planned", "20261202000000_drop").TrimEnd()[..^1]
        + ""","pending_approval":{"id":"apr_01jf8k2m4q0000000000000001","status":"pending","expires_at":"2026-12-09T09:00:00Z"}}""";

    [Fact]
    public async Task Up_applies_an_out_of_order_file_with_a_warning()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.WriteMigration("20261202000000_b.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(Answers.Migration("mig_b", "applied", "20261202000000_b", 1)));
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null))),
            _ => Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_a/apply", 200, Answers.Migration("mig_a", "applied", "20261201000000_a", 2));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes", "--json"));

        Assert.True(_cli.OutJson["applied"]![0]!["out_of_order"]!.GetValue<bool>());
        Assert.Empty(_cli.Error);
    }

    [Fact]
    public async Task Up_dry_run_prints_the_check_and_applies_nothing()
    {
        _cli.WriteMigration("20261201000000_drop.json", DropOld);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan, 200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: """["old","users.nickname"]""",
            sql: """["DROP TABLE \"old\"","ALTER TABLE \"users\" DROP COLUMN \"nickname\""]""",
            warnings: """[{"operation":1,"kind":"destructive","target":"users.nickname","message":"Drops users.nickname and every value in it."}]""")));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--dry-run", "--json"));

        var check = _cli.OutJson;
        Assert.True(check["dry_run"]!.GetValue<bool>());
        Assert.Equal(2, check["sql"]!.AsArray().Count);
        Assert.Equal(["old", "users.nickname"], check["confirm"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal("20261201000000_drop.json", check["warnings"]![0]!["file"]!.GetValue<string>());
        Assert.Equal(1, check["warnings"]![0]!["operation"]!.GetValue<int>());
        Assert.Single(_cli.Api.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Up_skips_the_combined_check_over_500_operations_but_still_counts_drops()
    {
        var many = string.Join(",", Enumerable.Range(0, 300).Select(i => $$"""{"type":"drop_table","table":"t{{i}}"}"""));
        _cli.WriteMigration("20261201000000_a.json", $$"""{"operations":[{{many}}]}""");
        _cli.WriteMigration("20261202000000_b.json", $$"""{"operations":[{{many}}]}""");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--json"));

        Assert.Empty(_cli.Api.To(HttpMethod.Post, Plan));
        Assert.Contains("t299", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_busy_apply_is_retried_with_the_same_key()
    {
        _cli.WriteMigration("20261201000000_a.json", CreatePosts);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Post, Plan,
            _ => Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null))),
            _ => Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a")));
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations/mig_a/apply",
            _ => Problem(409, "db.apply_in_progress", retryAfter: 3),
            _ => Json(200, Answers.Migration("mig_a", "applied", "20261201000000_a", 1)));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes"));

        var applies = _cli.Api.To(HttpMethod.Post, "/v1/db/default/migrations/mig_a/apply");
        Assert.Equal(2, applies.Count);
        Assert.Equal(applies[0].Header("Idempotency-Key"), applies[1].Header("Idempotency-Key"));
        Assert.Contains(TimeSpan.FromSeconds(3), _cli.Waits);
    }

    [Theory]
    [InlineData("""[{"type":"create_table","table":"t"},{"type":"drop_table","table":"t"}]""", "")]
    [InlineData("""[{"type":"drop_column","table":"u","column":"a"},{"type":"drop_table","table":"u"}]""", "u")]
    [InlineData("""[{"type":"rename_table","table":"u","new_name":"v"},{"type":"drop_column","table":"v","column":"a"}]""", "v.a")]
    [InlineData("""[{"type":"create_table","table":"t"},{"type":"drop_column","table":"t","column":"a"}]""", "")]
    [InlineData("""[{"type":"drop_table","table":"b"},{"type":"drop_table","table":"a"},{"type":"drop_column","table":"c","column":"x"}]""", "a,b,c.x")]
    public void The_local_confirm_count_follows_spec_0028(string operations, string expected)
    {
        var parsed = Commands.Db.MigrationFiles.Parse("x.json", System.Text.Encoding.UTF8.GetBytes($$"""{"operations":{{operations}}}"""));

        Assert.Equal(expected, string.Join(",", Commands.Db.MigrationFiles.LocalConfirm(parsed)));
    }

    [Theory]
    [InlineData("", "20261208120000_add_posts.json")]
    [InlineData("first-app", "20261222120000_add_notes.json")]
    public void The_docs_sample_migration_parses(string subfolder, string file)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        var folder = Path.Combine(root, "website", "samples", "cli", subfolder);
        var files = Commands.Db.MigrationFiles.Read(folder);

        var sample = Assert.Single(files);
        Assert.Equal(file, sample.File);
        Assert.NotEmpty(sample.Operations);
    }
}
