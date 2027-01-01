using System.IO.Compression;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano functions</c> (spec 0055, AC-15): create with the starter, list, delete, build and the build commands.</summary>
public sealed class FunctionTests : IDisposable
{
    private const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    private const string BuildId = "bld_01jf0000000000000000000000";
    private const string Hello = """{"id":"fnc_01jf0000000000000000000000","name":"hello","runtime":"node22","created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z","latest_build":null}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Build(string status, string failure = "null") => $$"""
        {"id":"{{BuildId}}","function":"hello","runtime":"node22","base_image":"orvano/orvano-runtime-node22:0.3.0","base_image_id":null,"status":"{{status}}","failure":{{failure}},
         "source_bytes":120,"source_sha256":"00","log_lines":2,"log_truncated":false,"created_at":"2026-12-10T12:00:00Z","started_at":null,"finished_at":null,"duration_ms":{{(status is "queued" or "building" ? "null" : "4200")}}}
        """;

    private static string Logs(int nextAfter, bool done, params string[] texts) =>
        $$"""{"lines":[{{string.Join(",", texts.Select((t, i) => $$"""{"seq":{{nextAfter - texts.Length + i + 1}},"stream":"{{(t.StartsWith('!') ? "system" : "stdout")}}","text":"{{t.TrimStart('!')}}","at":"2026-12-10T12:00:00Z"}"""))}}],"next_after":{{nextAfter}},"done":{{(done ? "true" : "false")}},"truncated":false}""";

    private const string LogsPath = $"/v1/functions/hello/builds/{BuildId}/logs";

    // ---- create -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_calls_the_server_then_writes_the_runtime_s_starter_into_a_new_folder()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/functions", 201, Hello);

        Assert.Equal(0, await _cli.RunAsync("functions", "create", "hello", "--runtime", "node22"));

        var sent = _cli.Api.To(HttpMethod.Post, "/v1/functions")[0];
        Assert.Equal("""{"name":"hello","runtime":"node22"}""", sent.Body);
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Equal(TestCli.ProjectId, sent.Header("Orvano-Project"));
        var folder = Path.Combine(_cli.Work, "hello");
        Assert.Equal(["index.js", "package.json"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("Hello from Orvano", File.ReadAllText(Path.Combine(folder, "index.js")), StringComparison.Ordinal);
        Assert.Contains("Build it with: orvano functions build hello", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_refuses_a_folder_with_files_before_it_calls_the_server()
    {
        _cli.SignIn();
        _cli.Link();
        var folder = Path.Combine(_cli.Work, "taken");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "mine");

        Assert.Equal(6, await _cli.RunAsync("functions", "create", "hello", "--runtime", "node22", "--dir", "taken", "--json"));

        Assert.Equal("cli.input_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
        Assert.Equal(["keep.txt"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Create_with_no_template_or_a_dry_run_writes_no_file()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/functions", 201, Hello);

        Assert.Equal(0, await _cli.RunAsync("functions", "create", "hello", "--runtime", "node22", "--no-template", "--json"));
        Assert.False(Directory.Exists(Path.Combine(_cli.Work, "hello")));
        Assert.Empty(_cli.OutJson["files"]!.AsArray());

        _cli.Api.On(HttpMethod.Post, "/v1/functions", 200, Answers.DryRun(Hello));
        Assert.Equal(0, await _cli.RunAsync("functions", "create", "hello", "--runtime", "node22", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Equal(2, _cli.OutJson["files"]!.AsArray().Count);
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));
        Assert.False(Directory.Exists(Path.Combine(_cli.Work, "hello")));
    }

    [Fact]
    public async Task A_server_refusal_leaves_the_folder_alone()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/functions", _ => Problem(409, "function.name_taken"));

        Assert.Equal(7, await _cli.RunAsync("functions", "create", "hello", "--runtime", "node22", "--json"));

        Assert.Equal("function.name_taken", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(_cli.Work, "hello")));
    }

    [Theory]
    [InlineData("node22")]
    [InlineData("dart3")]
    [InlineData("dotnet10")]
    public void Each_embedded_starter_equals_the_repo_s_template(string runtime)
    {
        var folder = Path.Combine(RepoRoot(), "runtimes", runtime, "template");
        var expected = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();

        var embedded = Templates.For(runtime);

        Assert.Equal(expected, embedded.Select(f => f.Path));
        Assert.All(embedded, f => Assert.Equal(File.ReadAllBytes(Path.Combine(folder, f.Path)), f.Bytes));
    }

    // ---- list and delete ----------------------------------------------------------------------------------------

    [Fact]
    public async Task List_walks_every_page()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=200", 200, $$"""{"data":[{{Hello}}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/functions?limit=200&cursor=c1", 200, """{"data":[],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("functions", "list"));
        Assert.Contains("hello\tnode22\t-\t-", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("functions", "list", "--json"));
        Assert.Equal("hello", _cli.OutJson["data"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Delete_deletes_and_an_agent_token_asks_for_an_approval()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Delete, "/v1/functions/hello", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("functions", "delete", "hello", "--dry-run", "--json"));
        Assert.False(_cli.OutJson["deleted"]!.GetValue<bool>());
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));

        Assert.Equal(0, await _cli.RunAsync("functions", "delete", "hello"));
        Assert.Contains("Deleted the function hello.", _cli.Out, StringComparison.Ordinal);

        // Spec 0070, AC-12: an agent token's delete waits for a person (function.request_delete), exit 10.
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/request_delete",
            _ => Json(200, """{"pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}"""));
        Assert.Equal(10, await _cli.RunAsync("functions", "delete", "hello", "--reason", "Replaced by hello2", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.approval_pending", error["code"]!.GetValue<string>());
        Assert.Equal("apr_01jf0000000000000000000000", error["approval"]!["id"]!.GetValue<string>());
        var asked = _cli.Api.To(HttpMethod.Post, "/v1/functions/hello/request_delete").Single();
        Assert.Equal("Replaced by hello2", asked.Json!["reason"]!.GetValue<string>());
        Assert.NotNull(asked.Header("Idempotency-Key"));
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/functions/hello").Skip(2));

        Assert.Equal(2, await _cli.RunAsync("functions", "delete", "hello", "--reason", new string('x', 501)));
    }

    // ---- build --------------------------------------------------------------------------------------------------

    private string NodeFolder()
    {
        var folder = Path.Combine(_cli.Work, "hello");
        Directory.CreateDirectory(Path.Combine(folder, "node_modules", "left"));
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "index.js"), "export default () => new Response('hi');");
        File.WriteAllText(Path.Combine(folder, "package.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "lib", "util.js"), "export const x = 1;");
        File.WriteAllText(Path.Combine(folder, "node_modules", "left", "pad.js"), "no");
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref");
        return folder;
    }

    [Fact]
    public async Task Build_uploads_the_folder_follows_the_log_and_exits_0_when_it_succeeds()
    {
        _cli.SignIn();
        _cli.Link();
        NodeFolder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds", 202, Build("queued"));
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait=25", 200, Logs(1, done: false, "!build started"));
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=1&limit=1000&wait=25", 200, Logs(2, done: true, "added 0 packages"));
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("succeeded"));

        Assert.Equal(0, await _cli.RunAsync("functions", "build", "hello"));

        var upload = _cli.Api.To(HttpMethod.Post, "/v1/functions/hello/builds")[0];
        Assert.NotNull(upload.Header("Idempotency-Key"));
        Assert.Contains("name=source; filename=source.zip", upload.Body, StringComparison.Ordinal);
        Assert.Contains("orvano: build started", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("added 0 packages", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Build {BuildId} succeeded in 4.2 s.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_exits_1_with_cli_build_failed_and_prints_the_build_with_json()
    {
        _cli.SignIn();
        _cli.Link();
        NodeFolder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds", 202, Build("queued"));
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait=25", 200, Logs(1, done: true, "npm ERR! nope"));
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("failed", """{"reason":"exit_code","exit_code":1}"""));

        Assert.Equal(1, await _cli.RunAsync("functions", "build", "hello", "--json"));

        Assert.Equal("failed", _cli.OutJson["build"]!["status"]!.GetValue<string>());
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.build_failed", error["code"]!.GetValue<string>());
        Assert.Contains("exit_code (exit code 1)", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("npm ERR", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_with_no_wait_prints_the_build_id_once_it_is_queued()
    {
        _cli.SignIn();
        _cli.Link();
        var folder = NodeFolder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds", 202, Build("queued"));

        Assert.Equal(0, await _cli.RunAsync("functions", "build", "hello", "--dir", folder, "--no-wait"));

        Assert.Equal(BuildId, _cli.Out.Trim());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait=25"));
    }

    [Fact]
    public async Task Build_dry_run_sends_the_header_and_reports_the_files()
    {
        _cli.SignIn();
        _cli.Link();
        NodeFolder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds", 200, Answers.DryRun(Build("queued"), 202));

        Assert.Equal(0, await _cli.RunAsync("functions", "build", "hello", "--dry-run", "--json"));

        Assert.Equal("true", _cli.Api.To(HttpMethod.Post, "/v1/functions/hello/builds")[0].Header("Orvano-Dry-Run"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Equal(["index.js", "lib/util.js", "package.json"], _cli.OutJson["files"]!.AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task Build_of_a_missing_folder_is_invalid_and_uploads_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);

        Assert.Equal(6, await _cli.RunAsync("functions", "build", "hello", "--json"));

        Assert.Equal("cli.input_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/builds"));
    }

    [Fact]
    public async Task Source_zip_leaves_out_each_runtime_s_outputs_and_skips_symbolic_links()
    {
        var folder = Path.Combine(_cli.Work, "app");
        foreach (var dir in new[] { ".git", ".orvano", "node_modules", ".dart_tool", "build", "bin", "obj", "src" })
        {
            Directory.CreateDirectory(Path.Combine(folder, dir));
            File.WriteAllText(Path.Combine(folder, dir, "file.txt"), dir);
        }

        File.WriteAllText(Path.Combine(folder, "main.txt"), "main");
        var linked = !OperatingSystem.IsWindows();
        if (linked)
        {
            File.CreateSymbolicLink(Path.Combine(folder, "secret.txt"), "/etc/hosts");
        }

        using (var node = await SourceZip.PackAsync(folder, "node22", TestContext.Current.CancellationToken))
        {
            Assert.Equal([".dart_tool/file.txt", "bin/file.txt", "build/file.txt", "main.txt", "obj/file.txt", "src/file.txt"], node.Files);
            Assert.Equal(linked ? ["secret.txt"] : Array.Empty<string>(), node.Skipped);
            using var zip = ZipFile.OpenRead(node.Path);
            Assert.Equal(node.Files, zip.Entries.Select(e => e.FullName));
            Assert.All(zip.Entries, e => Assert.Equal(new DateTime(1980, 1, 1), e.LastWriteTime.DateTime));
        }

        using (var dart = await SourceZip.PackAsync(folder, "dart3", TestContext.Current.CancellationToken))
        {
            Assert.Equal(["bin/file.txt", "main.txt", "node_modules/file.txt", "obj/file.txt", "src/file.txt"], dart.Files);
        }

        using var dotnet = await SourceZip.PackAsync(folder, "dotnet10", TestContext.Current.CancellationToken);
        Assert.Equal([".dart_tool/file.txt", "build/file.txt", "main.txt", "node_modules/file.txt", "src/file.txt"], dotnet.Files);

        var first = File.ReadAllBytes(dotnet.Path);
        using var again = await SourceZip.PackAsync(folder, "dotnet10", TestContext.Current.CancellationToken);
        Assert.Equal(first, File.ReadAllBytes(again.Path));
    }

    // The zip sits in the shared temporary folder and holds whatever the source folder holds.
    [Fact]
    public async Task The_packed_source_is_readable_by_its_owner_only()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        var folder = Path.Combine(_cli.Work, "src");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.js"), "export default () => {};");

        using var packed = await SourceZip.PackAsync(folder, "node22", TestContext.Current.CancellationToken);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(packed.Path));
        }
    }

    [Fact]
    public async Task A_source_file_nobody_may_read_ends_in_one_error_that_names_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only.");
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file.");
        _cli.SignIn();
        _cli.Link();
        Directory.CreateDirectory(Path.Combine(_cli.Work, "src"));
        var secret = Path.Combine(_cli.Work, "src", "secret.js");
        File.WriteAllText(secret, "x");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(secret, UnixFileMode.None);
        }

        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);

        Assert.Equal(1, await _cli.RunAsync("functions", "build", "hello", "--dir", "src", "--json"));

        Assert.Equal("cli.file_unreadable", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("secret.js", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pipe_and_a_socket_in_the_source_are_skipped()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Named pipes and sockets in a folder are a Unix thing.");
        // A socket's path holds about 100 characters, so this folder is a short one.
        var folder = Directory.CreateTempSubdirectory("ov").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "index.js"), "export default () => {};");
            File.WriteAllText(Path.Combine(folder, "empty.js"), "");
            using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", Path.Combine(folder, "pipe")))
            {
                await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, mkfifo.ExitCode);
            }

            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(folder, "sock")));

            // On its own thread: opening the pipe would wait for a writer that never comes.
            using var packed = await Task.Run(() => SourceZip.PackAsync(folder, "node22", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(["empty.js", "index.js"], packed.Files);
            Assert.Equal(["pipe", "sock"], packed.Skipped);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- builds -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_build_line_reaches_the_terminal_with_no_control_character(bool follow)
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait={(follow ? 25 : 0)}", 200, Logs(1, done: true, "a\\tb \\u001b[2Jc\\rd"));

        Assert.Equal(0, await _cli.RunAsync(["functions", "builds", "logs", "hello", BuildId, .. follow ? (string[])["--follow"] : []]));
        Assert.Equal("a\tb \\u001B[2Jc\\u000Dd", _cli.Out.TrimEnd());

        Assert.Equal(0, await _cli.RunAsync(["functions", "builds", "logs", "hello", BuildId, "--json", .. follow ? (string[])["--follow"] : []]));
        Assert.Equal("a\tb \u001b[2Jc\rd", _cli.OutJson["lines"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Builds_list_logs_and_cancel()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/builds?limit=200", 200, $$"""{"data":[{{Build("failed", """{"reason":"timeout","exit_code":null}""")}}],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("functions", "builds", "list", "hello"));
        Assert.Contains($"{BuildId}\tfailed\tnode22", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("\ttimeout", _cli.Out, StringComparison.Ordinal);

        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait=0", 200, Logs(2, done: false, "one", "two"));
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=2&limit=1000&wait=0", 200, Logs(2, done: false));
        Assert.Equal(0, await _cli.RunAsync("functions", "builds", "logs", "hello", BuildId));
        Assert.Equal("one\ntwo\n", _cli.Out.Replace("\r", "", StringComparison.Ordinal));

        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=0&limit=1000&wait=25", 200, Logs(1, done: false, "one"));
        _cli.Api.On(HttpMethod.Get, $"{LogsPath}?after=1&limit=1000&wait=25", 200, Logs(2, done: true, "!build canceled"));
        Assert.Equal(0, await _cli.RunAsync("functions", "builds", "logs", "hello", BuildId, "--follow", "--json"));
        Assert.True(_cli.OutJson["done"]!.GetValue<bool>());
        Assert.Equal(2, _cli.OutJson["lines"]!.AsArray().Count);

        _cli.Api.On(HttpMethod.Post, $"/v1/functions/hello/builds/{BuildId}/cancel", 200, Build("canceled"));
        Assert.Equal(0, await _cli.RunAsync("functions", "builds", "cancel", "hello", BuildId));
        Assert.Contains($"Canceled the build {BuildId}.", _cli.Out, StringComparison.Ordinal);

        _cli.Api.On(HttpMethod.Post, $"/v1/functions/hello/builds/{BuildId}/cancel", _ => Problem(409, "function_build.finished"));
        Assert.Equal(7, await _cli.RunAsync("functions", "builds", "cancel", "hello", BuildId, "--json"));
        Assert.Equal("function_build.finished", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    private static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The repo root was not found.");
    }
}
