using System.Text.Json;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>Spec 0104: nothing is applied before somebody said yes, and the plan says in plain words what changes.</summary>
public sealed class AskFirstTests : IDisposable
{
    private const string Applied = "/v1/db/default/migrations?status=applied&limit=200";
    private const string Plan = "/v1/db/default/migrations";
    private const string Notes = """
        {"operations":[{"type":"create_table","table":"notes"},
         {"type":"add_column","table":"notes","column":"title","column_type":"text","required":true},
         {"type":"add_column","table":"notes","column":"done","column_type":"boolean","default":false},
         {"type":"set_rules","table":"notes","rules":{"read":["owner","label:staff"],"create":["users"],"update":["owner"]}}]}
        """;

    private const string Closed = """{"operations":[{"type":"create_table","table":"notes"}]}""";
    private const string Drop = """{"operations":[{"type":"drop_table","table":"old"}]}""";

    private readonly TestCli _cli = new();

    public AskFirstTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    // One pending file, its check, its plan and its apply.
    private void Pending(string operations, string confirm = "[]", string database = "default", string folder = "", string? applied = null)
    {
        Directory.CreateDirectory(Path.Combine(_cli.MigrationsFolder, folder));
        _cli.WriteMigration(Path.Combine(folder, "20261201000000_a.json"), operations);
        var plan = $"/v1/db/{database}/migrations";
        _cli.Api.On(HttpMethod.Get, plan + "?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, $"/v1/db/{database}/schema", 200, """{"version":7,"tables":[]}""");
        _cli.Api.On(HttpMethod.Post, plan, sent => sent.Header("Orvano-Dry-Run") is not null
            ? Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: confirm, sql: """["SELECT 1","SELECT 2"]""")))
            : Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a", confirm: confirm)));
        _cli.Api.On(HttpMethod.Post, plan + "/mig_a/apply", 200, applied ?? Answers.Migration("mig_a", "applied", "20261201000000_a", 8));
    }

    private void AssertNothingApplied() =>
        Assert.All(_cli.Api.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.Equal("true", r.Header("Orvano-Dry-Run")));

    [Fact]
    public async Task Up_without_a_terminal_and_without_yes_prints_the_plan_and_applies_nothing()
    {
        Pending(Notes);

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up"));

        AssertNothingApplied();
        Assert.Empty(_cli.Out);
        Assert.Contains("""
            Ready to apply 1 migration file to blog, database default:
              20261201000000_a.json
                + Create table notes
                + Add column notes.title: text, required
                + Add column notes.done: boolean, optional, default false
                ~ Set who may use notes: read: the row's owner, users with the label staff; create: signed in users; update: the row's owner; delete: unchanged
            Run with --dry-run to see the 2 SQL statements.
            """.ReplaceLineEndings("\n"), _cli.Error.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("needs --yes. (cli.confirmation_required)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Hint: Run orvano db migrate up --yes\n", _cli.Error.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes"));
        Assert.Single(_cli.Api.To(HttpMethod.Post, Plan + "/mig_a/apply"));
    }

    [Theory]
    [InlineData("CI")]
    [InlineData("--no-input")]
    public async Task A_run_in_ci_or_with_no_input_does_not_ask_even_in_a_terminal(string how)
    {
        Pending(Notes);
        _cli.Terminal = true;
        _cli.Input = "y\n";
        if (how == "CI")
        {
            _cli.Env["CI"] = "true";
        }

        Assert.Equal(8, await _cli.RunAsync(how == "CI" ? ["db", "migrate", "up"] : ["db", "migrate", "up", how]));

        AssertNothingApplied();
        Assert.DoesNotContain("[y/N]", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_json_refusal_is_one_object_on_stderr_that_carries_the_plan()
    {
        Pending(Closed);

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--json"));

        Assert.Empty(_cli.Out);
        Assert.Single(_cli.Error.Trim().Split('\n'));
        var plan = _cli.ErrorJson["error"]!["plan"]!;
        Assert.False(plan["dry_run"]!.GetValue<bool>());
        Assert.Equal("default", plan["database"]!.GetValue<string>());
        Assert.Equal("""[{"sign":"\u002B","text":"Create table notes"}]""", plan["pending"]![0]!["changes"]!.ToJsonString());
        Assert.Equal("notes", Assert.Single(plan["closed_tables"]!.AsArray())!.GetValue<string>());

        // Another refusal has no plan field.
        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "up", "--reason", new string('x', 501), "--json"));
        Assert.False(_cli.ErrorJson["error"]!.AsObject().ContainsKey("plan"));
    }

    [Fact]
    public async Task The_hint_repeats_every_flag_that_was_given_and_quotes_it()
    {
        Pending("""{"operations":[{"type":"drop_table","table":"old"}]}""", """["old"]""", "analytics", "analytics");
        _cli.Api.On(HttpMethod.Get, "/v1/projects/" + TestCli.ProjectId, 200, $$"""{"id":"{{TestCli.ProjectId}}","name":"blog"}""");

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--url", TestCli.Url, "--project", TestCli.ProjectId, "--database", "analytics",
            "--reason", "Ada's idea", "--json"));

        Assert.Equal($"Run orvano db migrate up --url {TestCli.Url} --project {TestCli.ProjectId} --database analytics --reason 'Ada'\\''s idea' --yes --confirm old",
            _cli.ErrorJson["error"]!["hint"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_drop_needs_its_name_and_yes_when_nobody_can_answer()
    {
        Pending(Drop, """["old"]""");

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up"));
        Assert.Contains("- DROP table old: deletes every row in it", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Deletes data: old.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--yes"));
        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--confirm", "old"));
        Assert.Contains("Hint: Run orvano db migrate up --yes --confirm old", _cli.Error, StringComparison.Ordinal);
        AssertNothingApplied();

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes", "--confirm", "old"));
    }

    [Fact]
    public async Task In_a_terminal_the_plan_comes_before_the_first_question_with_json_too()
    {
        Pending(Drop, """["old"]""");
        _cli.Terminal = true;
        _cli.Input = "old\ny\n";

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--json"));

        var plan = _cli.Error.IndexOf("- DROP table old", StringComparison.Ordinal);
        var names = _cli.Error.IndexOf("Type each name to confirm", StringComparison.Ordinal);
        var question = _cli.Error.IndexOf("Apply these migrations? [y/N]", StringComparison.Ordinal);
        Assert.True(plan >= 0 && plan < names && names < question, _cli.Error);
    }

    [Fact]
    public async Task An_agent_token_needs_yes_too_and_its_drop_then_waits_for_a_person()
    {
        _cli.SignInAgent();
        Pending(Drop, """["old"]""", applied: Answers.Migration("mig_a", "planned", "20261201000000_a").TrimEnd()[..^1]
            + ""","pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}""");

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up", "--confirm", "old"));
        AssertNothingApplied();
        Assert.Equal(10, await _cli.RunAsync("db", "migrate", "up", "--yes", "--confirm", "old"));
        Assert.Contains("apr_01jf0000000000000000000000", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_and_a_run_with_nothing_pending_need_no_yes()
    {
        Pending(Notes);

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--dry-run"));
        Assert.Contains("    + Create table notes", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("  SELECT 1;", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("A real run needs --yes here", _cli.Out, StringComparison.Ordinal);
        AssertNothingApplied();

        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page(Answers.Migration("mig_a", "applied", "20261201000000_a", 1)));
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up"));
        Assert.Contains("Nothing to apply", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_table_with_no_rules_is_named_before_and_after_the_run()
    {
        Pending(Closed);
        const string Text = "Note: notes has no rules, so it is closed. Your app's users and visitors get 404 db.table_not_found, as if it did not exist;";

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up"));
        Assert.Contains(Text, _cli.Error, StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes"));
        Assert.Contains(Text, _cli.Out, StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "up", "--yes", "--json"));
        Assert.Equal("""["notes"]""", _cli.OutJson["closed_tables"]!.ToJsonString());
    }

    [Theory]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"create_table","table":"b"}]""", "a,b")]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"rename_table","table":"a","new_name":"b"}]""", "b")]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"drop_table","table":"a"}]""", "")]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"set_rules","table":"a","rules":{"read":["any"]}}]""", "")]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"set_rules","table":"a","rules":{"read":[],"create":null}}]""", "a")]
    [InlineData("""[{"type":"create_table","table":"a"},{"type":"set_rules","table":"a","rules":{"read":["any"]}},{"type":"set_rules","table":"a","rules":{"read":[]}}]""", "a")]
    [InlineData("""[{"type":"add_column","table":"old","column":"x","column_type":"text"},{"type":"set_rules","table":"old","rules":{"read":[]}}]""", "")]
    public void Closed_tables_are_the_ones_made_here_with_nobody_in_any_rule(string operations, string expected) =>
        Assert.Equal(expected, string.Join(",", MigrationChanges.ClosedTables(Elements(operations))));

    [Theory]
    [InlineData("""{"type":"rename_table","table":"a","new_name":"b"}""", "~ Rename table a to b")]
    [InlineData("""{"type":"rename_column","table":"a","column":"x","new_name":"y"}""", "~ Rename column a.x to y")]
    [InlineData("""{"type":"add_column","table":"a","column":"x","column_type":"enum","values":["on","off"],"default":"on","unique":true}""", "+ Add column a.x: enum, optional, default \"on\", unique, one of on, off")]
    [InlineData("""{"type":"add_column","table":"a","column":"x","column_type":"relation","references":"b","on_delete":"set_null"}""", "+ Add column a.x: relation, optional, points at b (on delete: set null)")]
    [InlineData("""{"type":"add_column","table":"a","column":"x","column_type":"relation","references":"b"}""", "+ Add column a.x: relation, optional, points at b (on delete: restrict)")]
    [InlineData("""{"type":"add_column","table":"a","column":"x","column_type":"file","bucket":"pics","on_row_delete":"delete"}""", "+ Add column a.x: file, optional, file in bucket pics (on row delete: delete)")]
    [InlineData("""{"type":"alter_column","table":"a","column":"x","required":true,"drop_default":true}""", "~ Change column a.x: required, no default")]
    [InlineData("""{"type":"alter_column","table":"a","column":"x","required":false,"default":3,"values":["a"],"on_delete":"cascade","bucket":"b","on_row_delete":"keep"}""", "~ Change column a.x: optional, default 3, one of a, on delete: cascade, bucket b, on row delete: keep")]
    [InlineData("""{"type":"drop_column","table":"a","column":"x"}""", "- DROP column a.x: deletes its value in every row")]
    [InlineData("""{"type":"create_index","table":"a","columns":["x","y"],"unique":true}""", "+ Add index on a (x, y), unique")]
    [InlineData("""{"type":"drop_index","table":"a","index":"a_x_idx"}""", "- Drop index a_x_idx")]
    [InlineData("""{"type":"set_rules","table":"a","rules":{"read":["any"],"create":["guests","user:usr_1"],"update":[]}}""", "~ Set who may use a: read: anyone; create: signed out visitors, the user usr_1; update: nobody; delete: unchanged")]
    [InlineData("""{"type":"paint","table":"a"}""", "~ paint on a")]
    [InlineData("""{"type":"add_column"}""", "+ Add column ?.?: ?, optional")]
    public void Each_operation_reads_as_one_line(string operation, string expected)
    {
        var line = Assert.Single(MigrationChanges.Lines(Elements($"[{operation}]")));

        Assert.Equal(expected, $"{line.Sign} {line.Text}");
    }

    [Fact]
    public async Task Text_from_a_file_cannot_write_to_the_terminal_or_into_the_command_of_the_hint()
    {
        // Over 500 operations no check runs, so the names come from the files alone.
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":7,"tables":[]}""");
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        const string Evil = "x; rm -rf ~\\u001b[2J\\u202e\\n$(id)";
        var many = string.Join(",", Enumerable.Range(0, 499).Select(i => $$"""{"type":"create_table","table":"t{{i}}"}"""));
        _cli.WriteMigration("20261201000000_a.json", $$"""{"operations":[{"type":"drop_table","table":"{{Evil}}"},{{many}}]}""");
        _cli.WriteMigration("20261202000000_b.json", $$"""{"operations":[{"type":"add_column","table":"t1","column":"c","column_type":"text","default":"{{new string('a', 200)}}"}]}""");

        Assert.Equal(8, await _cli.RunAsync("db", "migrate", "up"));

        Assert.DoesNotContain('\u001b', _cli.Error);
        Assert.DoesNotContain('\u202e', _cli.Error);
        Assert.Contains(@"- DROP table x; rm -rf ~\u001B[2J\u202E\u000A$(id): deletes every row in it", _cli.Error, StringComparison.Ordinal);
        Assert.Contains(@"--confirm 'x; rm -rf ~\u001B[2J\u202E\u000A$(id)'", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"default \"{new string('a', 80)}…\"", _cli.Error, StringComparison.Ordinal);
    }

    // ---- orvano apply (AC-3) ----

    private void ConfigFile(string json) => File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), json);

    [Fact]
    public async Task Apply_without_a_terminal_needs_yes_for_a_plan_that_only_adds()
    {
        ConfigFile("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        Pending(Closed);
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());

        Assert.Equal(8, await _cli.RunAsync("apply", "--deploy", "--reason", "First table"));
        Assert.Contains("      + Create table notes", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Note: notes has no rules", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Hint: Run orvano apply --deploy --reason 'First table' --yes", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(8, await _cli.RunAsync("apply", "--json"));
        var migrations = _cli.ErrorJson["error"]!["plan"]!["migrations"]!;
        Assert.Equal("Create table notes", migrations["pending"]![0]!["changes"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("""[{"database":"default","table":"notes"}]""", migrations["closed_tables"]!.ToJsonString());
        AssertNothingApplied();

        Assert.Equal(0, await _cli.RunAsync("apply", "--dry-run"));
        Assert.Contains("A real run needs --yes here", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(0, await _cli.RunAsync("apply", "--yes"));
        Assert.Contains("Note: notes has no rules", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_in_a_terminal_shows_the_plan_before_its_questions_with_json_too()
    {
        ConfigFile("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        Pending(Drop, """["old"]""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Terminal = true;
        _cli.Input = "old\nn\n";

        Assert.Equal(130, await _cli.RunAsync("apply", "--json"));

        var plan = _cli.Error.IndexOf("- DROP table old", StringComparison.Ordinal);
        var names = _cli.Error.IndexOf("Type each name to confirm", StringComparison.Ordinal);
        var question = _cli.Error.IndexOf("[y/N]", StringComparison.Ordinal);
        Assert.True(plan >= 0 && plan < names && names < question, _cli.Error);
        AssertNothingApplied();
    }

    [Fact]
    public async Task A_refusal_that_repeats_a_file_cannot_write_to_the_terminal_from_plan_or_apply()
    {
        ConfigFile("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261201000000_a.json", Closed);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":7,"tables":[]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations", 422,
            """{"code":"validation.failed","detail":"Bad \u001b[2J.","errors":[{"field":"operations[0].rules.read[0]","code":"invalid","detail":"'\u001b[2J\u202e' is not a principal."}]}""");

        foreach (var command in new[] { "plan", "apply" })
        {
            await _cli.RunAsync(command);
            var all = _cli.Out + _cli.Error;
            Assert.DoesNotContain('\u001b', all);
            Assert.DoesNotContain('\u202e', all);
            Assert.Contains(@"'\u001B[2J\u202E' is not a principal.", all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_refusal_in_the_middle_of_a_saved_plan_does_not_send_you_back_to_that_plan()
    {
        ConfigFile("""{ "version": 1, "database": { "migrations": "orvano/migrations" } }""");
        _cli.WriteMigration("20261201000000_a.json", Closed);
        _cli.Api.On(HttpMethod.Get, Applied, 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":7,"tables":[]}""");
        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Post, "/v1/db/default/migrations", sent => sent.Header("Orvano-Dry-Run") is not null
            ? Json(200, Answers.DryRun(Answers.Migration("mig_check", "planned", null, confirm: "[]", sql: """["SELECT 1"]""")))
            : Json(201, Answers.Migration("mig_a", "planned", "20261201000000_a", confirm: """["late"]""")));
        _cli.Api.On(HttpMethod.Delete, "/v1/db/default/migrations/mig_a", _ => Empty(204));
        var saved = Path.Combine(_cli.Work, "saved.json");
        Assert.Equal(0, await _cli.RunAsync("plan", "--out", saved));

        Assert.Equal(8, await _cli.RunAsync("apply", "--plan", saved, "--yes"));

        Assert.Contains("Hint: Run orvano plan to see what is left, then orvano apply --yes --confirm late", _cli.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("notes.done", "notes.done", "notes.done")]
    [InlineData("Tidy up", "'Tidy up'", "\"Tidy up\"")]
    [InlineData("Ada's", "'Ada'\\''s'", "\"Ada's\"")]
    [InlineData("$(id)`x`%A%\"", "'$(id)`x`%A%\"'", "\"\\u0024(id)\\u0060x\\u0060\\u0025A\\u0025\\u0022\"")]
    [InlineData("C:\\my plans\\", "'C:\\my plans\\'", "\"C:\\my plans\\\\\"")]
    [InlineData("a\nb", "'a\\u000Ab'", "\"a\\u000Ab\"")]
    public void A_value_in_the_hint_is_one_word_that_no_shell_acts_on(string value, string unix, string windows)
    {
        Assert.Equal(unix, Rerun.Quote(value, windows: false));
        Assert.Equal(windows, Rerun.Quote(value, windows: true));
    }

    // ---- every command that asks (AC-3a) ----

    /// <summary>Each file that asks a question, and what a run that cannot ask does instead.</summary>
    private static readonly Dictionary<string, string> Asking = new(StringComparer.Ordinal)
    {
        ["Core/CliContext.cs"] = "Ask itself",
        ["Core/Operations/OperationCommand.cs"] = "--yes, else cli.confirmation_required",
        ["Commands/AgentTokens/AgentTokenCommands.cs"] = "--name and --scope, else cli.input_required",
        ["Commands/Config/PullCommand.cs"] = "--force, else cli.file_exists",
        ["Commands/Db/DbBackupCommands.cs"] = "--confirm, else cli.confirmation_required",
        ["Commands/Db/MigrationRunner.cs"] = "--yes and --confirm, else cli.confirmation_required (db migrate up, apply)",
        ["Commands/Dev/DevCommands.cs"] = "--yes, else cli.confirmation_required",
        ["Commands/Init/InitCommand.cs"] = "--project or --new-project, else cli.input_required",
        ["Commands/Link/LinkCommand.cs"] = "--project, else cli.input_required",
        ["Commands/Server/ServerAnswers.cs"] = "its flags, else cli.input_required; the names it can work out have defaults",
        ["Commands/Server/ServerBackups.cs"] = "--yes, else cli.confirmation_required",
        ["Commands/Server/ServerRollback.cs"] = "--yes, else cli.confirmation_required",
        ["Commands/Server/ServerUpgrade.cs"] = "--yes, else cli.confirmation_required",
        ["Commands/Storage/StorageCommands.cs"] = "--yes, else cli.confirmation_required",
    };

    [Fact]
    public void Every_file_that_asks_is_listed_with_what_happens_when_nobody_can_answer()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        var cli = Path.Combine(root, "cli", "Orvano.Cli");
        var asking = Directory.EnumerateFiles(cli, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(cli, path).Replace('\\', '/'))
            .Where(path => !path.StartsWith("obj/", StringComparison.Ordinal) && !path.StartsWith("bin/", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(Path.Combine(cli, path)) is var text
                && (text.Contains("context.Ask(", StringComparison.Ordinal) || text.Contains("public string? Ask(", StringComparison.Ordinal)));

        // A new file here: say what the command does when nobody can answer, and test it.
        Assert.Equal(Asking.Keys.Order(StringComparer.Ordinal), asking.Order(StringComparer.Ordinal));
    }

    private static List<JsonElement> Elements(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray()];
}
