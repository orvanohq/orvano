using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano db backup</c> and <c>orvano db restore</c> (spec 0092, AC-17) over a fake API.</summary>
public sealed class DbBackupTests : IDisposable
{
    private static readonly string BackupId = Orvano.Wire.Ids.BackupId.New().ToString();
    private static readonly string SafetyId = Orvano.Wire.Ids.BackupId.New().ToString();
    private static readonly string RestoreId = Orvano.Wire.Ids.RestoreId.New().ToString();

    private readonly TestCli _cli = new();

    public DbBackupTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    private static string BackupPath => $"/v1/db/backups/{BackupId}";

    private static string RestorePath => $"/v1/db/backups/{BackupId}/restore";

    private static string RestoreGet => $"/v1/db/restores/{RestoreId}";

    private static string Backup(string status, string failure = "null", string size = "null") => $$"""
        {"id":"{{BackupId}}","kind":"project","status":"{{status}}","target":"local","created_at":"2026-12-15T12:00:00Z","started_at":null,"finished_at":null,
         "expires_at":null,"total_bytes":{{size}},"database_bytes":{{size}},"files_bytes":0,"orvano_version":"0.3.0","failure_reason":{{failure}},
         "requested_by":null,"schema_matches":true,"restorable":false}
        """;

    private static string Restore(string status, string safety = "null", string failure = "null", string tables = "null", string rows = "null", string replaced = "null") => $$"""
        {"id":"{{RestoreId}}","backup_id":"{{BackupId}}","safety_backup_id":{{safety}},"status":"{{status}}","created_at":"2026-12-15T12:00:00Z","started_at":null,
         "finished_at":null,"tables":{{tables}},"rows":{{rows}},"failure_reason":{{failure}},"requested_by":"acc_01jf0000000000000000000000","replaced_tables":{{replaced}}}
        """;

    private const string Replaced = """["notes","posts"]""";

    /// <summary>The restore request: its dry run, then the real one.</summary>
    private void ScriptRestoreRequest() =>
        _cli.Api.On(HttpMethod.Post, RestorePath, sent => sent.Header("Orvano-Dry-Run") == "true"
            ? Json(201, Answers.DryRun(Restore("queued", replaced: Replaced)))
            : Json(201, Restore("queued", replaced: Replaced)));

    // ---- orvano db backup ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Backup_starts_one_and_follows_it_until_it_succeeds()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 201, Backup("queued"));
        _cli.Api.On(HttpMethod.Get, BackupPath, _ => Json(200, Backup("running")), _ => Json(200, Backup("succeeded", size: "1536")));

        Assert.Equal(0, await _cli.RunAsync("db", "backup"));

        var sent = _cli.Api.To(HttpMethod.Post, "/v1/db/backups").Single();
        Assert.Equal(TestCli.ProjectId, sent.Header("Orvano-Project"));
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Equal(2, _cli.Api.To(HttpMethod.Get, BackupPath).Count);
        Assert.All(_cli.Waits, wait => Assert.Equal(DbBackupCommands.PollInterval, wait));
        Assert.Contains($"Backed up the rows of blog: {BackupId} (1.5 KiB).", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"orvano db restore {BackupId}", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backup_with_json_prints_the_final_body_only()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 201, Backup("queued"));
        _cli.Api.On(HttpMethod.Get, BackupPath, 200, Backup("succeeded", size: "10"));

        Assert.Equal(0, await _cli.RunAsync("db", "backup", "--json"));

        Assert.Equal(BackupId, _cli.OutJson["id"]!.GetValue<string>());
        Assert.Equal("succeeded", _cli.OutJson["status"]!.GetValue<string>());
        Assert.True(_cli.OutJson["schema_matches"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Backup_with_no_wait_prints_the_queued_backup_and_reads_nothing_more()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 201, Backup("queued"));

        Assert.Equal(0, await _cli.RunAsync("db", "backup", "--no-wait", "--json"));

        Assert.Equal("queued", _cli.OutJson["status"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, BackupPath));
        Assert.Empty(_cli.Waits);
    }

    [Fact]
    public async Task A_failed_backup_exits_1_with_its_reason()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 201, Backup("queued"));
        _cli.Api.On(HttpMethod.Get, BackupPath, 200, Backup("failed", failure: "\"out_of_space\""));

        Assert.Equal(ExitCodes.Failed, await _cli.RunAsync("db", "backup", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.backup_failed", error["code"]!.GetValue<string>());
        Assert.Contains("disk space", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Out);
    }

    [Theory]
    [InlineData("backup.in_progress", ExitCodes.Conflict)]
    [InlineData("backup.disabled", ExitCodes.Unavailable)]
    public async Task Backup_refusals_exit_by_their_class(string code, int exitCode)
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", _ => Problem(409, code));

        Assert.Equal(exitCode, await _cli.RunAsync("db", "backup", "--json"));

        Assert.Equal(code, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Backup_dry_run_sends_the_header_and_starts_nothing()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 200, Answers.DryRun(Backup("queued")));

        Assert.Equal(0, await _cli.RunAsync("db", "backup", "--dry-run", "--json"));

        Assert.Equal("true", _cli.Api.To(HttpMethod.Post, "/v1/db/backups").Single().Header("Orvano-Dry-Run"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, BackupPath));
    }

    // ---- orvano db restore -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Restore_shows_the_dry_run_then_restores_and_follows_it()
    {
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, _ => Json(200, Restore("running")),
            _ => Json(200, Restore("succeeded", safety: $"\"{SafetyId}\"", tables: "2", rows: "40")));

        Assert.Equal(0, await _cli.RunAsync("db", "restore", BackupId, "--yes"));

        var posts = _cli.Api.To(HttpMethod.Post, RestorePath);
        Assert.Equal(2, posts.Count);
        Assert.Equal("true", posts[0].Header("Orvano-Dry-Run"));
        Assert.Null(posts[1].Header("Orvano-Dry-Run"));
        Assert.Equal(TestCli.ProjectId, posts[1].Header("Orvano-Project"));
        Assert.Contains("This replaces every row of: notes, posts. A backup of the current rows is taken first.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Restored 2 tables and 40 rows of blog from {BackupId}.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Safety backup: {SafetyId}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"orvano db restore {SafetyId}", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_with_json_prints_the_final_restore()
    {
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, 200, Restore("succeeded", safety: $"\"{SafetyId}\"", tables: "2", rows: "40"));

        Assert.Equal(0, await _cli.RunAsync("db", "restore", BackupId, "--yes", "--json"));

        Assert.Equal(RestoreId, _cli.OutJson["id"]!.GetValue<string>());
        Assert.Equal(SafetyId, _cli.OutJson["safety_backup_id"]!.GetValue<string>());
        Assert.Equal(40, _cli.OutJson["rows"]!.GetValue<long>());
    }

    [Fact]
    public async Task Restore_with_no_terminal_and_no_yes_exits_8_after_the_dry_run_only()
    {
        ScriptRestoreRequest();

        Assert.Equal(ExitCodes.ConfirmationRequired, await _cli.RunAsync("db", "restore", BackupId, "--json"));

        Assert.Equal("cli.confirmation_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains($"orvano db restore {BackupId} --yes", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("true", Assert.Single(_cli.Api.To(HttpMethod.Post, RestorePath)).Header("Orvano-Dry-Run"));
    }

    [Theory]
    [InlineData("blog\n", true)]
    [InlineData("restore\n", false)]
    [InlineData("", false)]
    public async Task Restore_at_a_terminal_goes_on_only_after_the_project_name(string typed, bool goesOn)
    {
        _cli.Terminal = true;
        _cli.Input = typed;
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, 200, Restore("succeeded", safety: $"\"{SafetyId}\"", tables: "2", rows: "40"));

        var code = await _cli.RunAsync("db", "restore", BackupId);

        Assert.Contains("Type the project's name (blog)", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(goesOn ? 0 : ExitCodes.ConfirmationRequired, code);
        Assert.Equal(goesOn ? 2 : 1, _cli.Api.To(HttpMethod.Post, RestorePath).Count);
    }

    [Fact]
    public async Task A_failed_restore_exits_1_naming_the_reason_and_the_safety_backup()
    {
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, 200, Restore("failed", safety: $"\"{SafetyId}\"", failure: "\"load_failed\""));

        Assert.Equal(ExitCodes.Failed, await _cli.RunAsync("db", "restore", BackupId, "--yes", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.restore_failed", error["code"]!.GetValue<string>());
        Assert.Contains("rolled back", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains($"Safety backup: {SafetyId}.", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Out);
    }

    [Fact]
    public async Task A_read_that_fails_while_following_says_the_restore_keeps_running()
    {
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, _ => Problem(403, "auth.role_required"));

        Assert.Equal(ExitCodes.Forbidden, await _cli.RunAsync("db", "restore", BackupId, "--yes", "--json"));

        Assert.Equal("auth.role_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        var hint = _cli.ErrorJson["error"]!["hint"]!.GetValue<string>();
        Assert.Contains($"Restore {RestoreId} keeps running on the server; do not start it again.", hint, StringComparison.Ordinal);
        Assert.Single(_cli.Api.To(HttpMethod.Post, RestorePath), sent => sent.Header("Orvano-Dry-Run") != "true");
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("backup")]
    public async Task Stopping_while_following_says_the_work_keeps_running(string command)
    {
        ScriptRestoreRequest();
        _cli.Api.On(HttpMethod.Get, RestoreGet, 200, Restore("running"));
        _cli.Api.On(HttpMethod.Post, "/v1/db/backups", 201, Backup("queued"));
        _cli.Api.On(HttpMethod.Get, BackupPath, 200, Backup("running"));
        _cli.StopAfterWaits = 2;

        Assert.Equal(ExitCodes.Interrupted, await _cli.RunAsync(command == "restore" ? ["db", "restore", BackupId, "--yes", "--json"] : ["db", "backup", "--json"]));

        Assert.Equal("cli.interrupted", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("keeps running on the server", _cli.ErrorJson["error"]!["hint"]?.GetValue<string>() ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_with_no_wait_prints_the_queued_restore()
    {
        ScriptRestoreRequest();

        Assert.Equal(0, await _cli.RunAsync("db", "restore", BackupId, "--yes", "--no-wait", "--json"));

        Assert.Equal("queued", _cli.OutJson["status"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, RestoreGet));
    }

    [Fact]
    public async Task Restore_dry_run_prints_the_plan_and_restores_nothing()
    {
        ScriptRestoreRequest();

        Assert.Equal(0, await _cli.RunAsync("db", "restore", BackupId, "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Equal(["notes", "posts"], _cli.OutJson["replaced_tables"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Single(_cli.Api.To(HttpMethod.Post, RestorePath));
    }

    [Theory]
    [InlineData("db_backup.schema_changed", 409, ExitCodes.Conflict)]
    [InlineData("backup.in_progress", 409, ExitCodes.Conflict)]
    [InlineData("backup.not_found", 404, ExitCodes.NotFound)]
    public async Task Restore_refusals_in_the_dry_run_exit_by_their_class(string code, int status, int exitCode)
    {
        _cli.Api.On(HttpMethod.Post, RestorePath, _ => Problem(status, code));

        Assert.Equal(exitCode, await _cli.RunAsync("db", "restore", BackupId, "--yes", "--json"));

        Assert.Equal(code, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Single(_cli.Api.To(HttpMethod.Post, RestorePath));
    }

    [Fact]
    public async Task An_agent_token_may_not_restore_and_calls_nothing()
    {
        using var cli = new TestCli();
        cli.SignInAgent();

        Assert.Equal(ExitCodes.Forbidden, await cli.RunAsync("db", "restore", BackupId, "--yes", "--json"));

        Assert.Equal("cli.agent_token_not_allowed", cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(cli.Api.Requests);
    }

    [Fact]
    public async Task A_backup_argument_that_is_not_an_id_is_a_usage_error()
    {
        Assert.Equal(ExitCodes.Usage, await _cli.RunAsync("db", "restore", "../etc", "--yes"));

        Assert.Empty(_cli.Api.Requests);
    }
}
