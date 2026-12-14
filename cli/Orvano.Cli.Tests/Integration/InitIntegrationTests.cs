using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests.Integration;

/// <summary>
/// <c>orvano init</c> against a real Orvano (spec 0079, AC-26): a new project with every editor, the rerun, a conflict,
/// <c>orvano plan</c> after init, the <c>dart</c> template's first call and the <c>next</c> template's build on the local
/// SDKs. Uses its own <c>cli_token_init</c> and skips without <c>.sdk-test-server.json</c>, like the CLI suite.
/// </summary>
[Collection(SharedTestServer.Name)]
public sealed class InitIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-init-integration", Guid.NewGuid().ToString("N"));
    private readonly SocketsHttpHandler _handler = new() { AllowAutoRedirect = false };
    private readonly StringBuilder _seen = new();

    public InitIntegrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _handler.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Init_sets_up_a_new_project_with_a_template_and_every_editor_and_runs_again_quietly()
    {
        var server = Server();
        var url = server["url"]!.GetValue<string>();
        var token = server["cli_token_init"]?.GetValue<string>()
            ?? throw new InvalidOperationException("The test server file has no cli_token_init. Restart tools/Orvano.SdkTestServer.");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var name = $"init-{suffix}";

        var (code, _, error) = await RunAsync(_root, "login", "--url", url, "--token", token, "--json");
        Assert.True(code == 0, error);
        string[] args = ["init", "next-app", "--new-project", name, "--template", "next", "--agent", "--editor", "claude,codex,cursor,copilot,gemini", "--no-input", "--json"];
        (code, var output, error) = await RunAsync(_root, args);
        Assert.True(code == 0, error);
        var result = Json(output);
        var project = result["project"]!["id"]!.GetValue<string>();
        try
        {
            Assert.True(result["project"]!["created"]!.GetValue<bool>());
            var app = Path.Combine(_root, "next-app");
            foreach (var file in new[] { ".orvano/link.json", "orvano.json", "package.json", ".env.local", "AGENTS.md", "CLAUDE.md", ".mcp.json", ".codex/config.toml", ".cursor/mcp.json", ".vscode/mcp.json", ".gemini/settings.json" })
            {
                Assert.True(File.Exists(Path.Combine(app, file)), file);
            }

            Assert.Contains($"NEXT_PUBLIC_ORVANO_PROJECT={project}", await File.ReadAllTextAsync(Path.Combine(app, ".env.local"), TestContext.Current.CancellationToken), StringComparison.Ordinal);

            // AC-6: orvano.json is what pull writes, so plan shows no change.
            (code, _, error) = await RunAsync(app, "plan", "--check", "--json");
            Assert.True(code == 0, error);

            // AC-24: the same command again changes nothing and creates no second project.
            (code, output, error) = await RunAsync(_root, args);
            Assert.True(code == 0, error);
            var again = Json(output);
            Assert.Equal(project, again["project"]!["id"]!.GetValue<string>());
            Assert.False(again["project"]!["created"]!.GetValue<bool>());
            Assert.All(again["files"]!.AsArray(), f => Assert.Contains(f!["action"]!.GetValue<string>(), (string[])["unchanged", "kept"]));

            // AC-9: a different file where the template writes one stops the run, and nothing is written.
            var mine = Path.Combine(_root, "mine");
            Directory.CreateDirectory(mine);
            await File.WriteAllTextAsync(Path.Combine(mine, "pubspec.yaml"), "name: mine\n", TestContext.Current.CancellationToken);
            (code, _, error) = await RunAsync(_root, "init", "mine", "--project", project, "--template", "dart", "--no-input", "--json");
            Assert.Equal(7, code);
            Assert.Equal("cli.file_exists", Json(error)["error"]!["code"]!.GetValue<string>());
            Assert.Equal(["pubspec.yaml"], Directory.EnumerateFileSystemEntries(mine).Select(Path.GetFileName));

            // The dart template's first call signs a user up against the new project (AC-10).
            (code, _, error) = await RunAsync(_root, "init", "dart-app", "--project", project, "--template", "dart", "--no-input", "--json");
            Assert.True(code == 0, error);
            var dart = Path.Combine(_root, "dart-app");
            await File.WriteAllTextAsync(Path.Combine(dart, "pubspec_overrides.yaml"),
                $"dependency_overrides:\n  orvano:\n    path: {Path.Combine(ConfigFileTests.RepoRoot(), "sdks", "dart", "orvano")}\n", TestContext.Current.CancellationToken);
            await ExecAsync(dart, "dart", ["pub", "get"]);
            await ExecAsync(dart, "dart", ["format", "--output=none", "--set-exit-if-changed", "lib", "bin", "test"]);
            await ExecAsync(dart, "dart", ["analyze", "--fatal-infos"]);
            var signedUp = await ExecAsync(dart, "dart", ["run", "bin/main.dart", "sign-up", $"{name}@example.com"], ("ORVANO_PASSWORD", "correct horse battery 0079"));
            Assert.Contains($"Signed in as {name}@example.com", signedUp, StringComparison.Ordinal);

            // The flutter template's files (its CI job analyzes and tests it).
            (code, _, error) = await RunAsync(_root, "init", "flutter-app", "--project", project, "--template", "flutter", "--no-input", "--json");
            Assert.True(code == 0, error);
            Assert.Contains($"'{project}'", await File.ReadAllTextAsync(Path.Combine(_root, "flutter-app", "lib", "orvano_options.dart"), TestContext.Current.CancellationToken),
                StringComparison.Ordinal);

            // The next template builds on the local SDK (AC-26).
            var sdk = Path.Combine(ConfigFileTests.RepoRoot(), "sdks", "ts", "orvano");
            await ExecAsync(sdk, "pnpm", ["run", "build"]);
            var packed = Path.Combine(_root, "packed");
            Directory.CreateDirectory(packed);
            await ExecAsync(sdk, "pnpm", ["pack", "--pack-destination", packed]);
            var tarball = Directory.GetFiles(packed, "*.tgz").Single();
            await ExecAsync(app, "npm", ["install", "--no-audit", "--no-fund", tarball]);
            await ExecAsync(app, "npx", ["next", "build"]);

            // No token reaches any output or any file init wrote.
            var written = string.Join('\n', Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.Contains($"{Path.DirectorySeparatorChar}.next{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.Contains($"{Path.DirectorySeparatorChar}.dart_tool{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.Contains($"{Path.DirectorySeparatorChar}config{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !f.EndsWith(".tgz", StringComparison.Ordinal))
                .Select(File.ReadAllText));
            Assert.DoesNotContain(token, written, StringComparison.Ordinal);
            Assert.DoesNotContain(token, _seen.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await RunAsync(_root, "projects", "delete", project, "--yes");
        }
    }

    private static JsonNode Json(string text) => JsonNode.Parse(text.Trim().Split('\n')[^1])!;

    private async Task<string> ExecAsync(string folder, string program, string[] args, params (string Name, string Value)[] env)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() && program is "npm" or "npx" or "pnpm" ? program + ".cmd" : program)
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var (name, value) in env)
        {
            start.Environment[name] = value;
        }

        start.Environment["NEXT_TELEMETRY_DISABLED"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {program}.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        await process.WaitForExitAsync(timeout.Token);
        var text = await output + await error;
        _seen.Append(text);
        Assert.True(process.ExitCode == 0, $"{program} {string.Join(' ', args)} exited {process.ExitCode}:\n{text}");
        return text;
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(string folder, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new CliHost
        {
            Out = output,
            Error = error,
            In = new StringReader(""),
            InputIsTerminal = false,
            GetEnvironment = name => name == "ORVANO_CONFIG_DIR" ? Path.Combine(_root, "config") : null,
            WorkingDirectory = folder,
            HomeDirectory = _root,
            MachineName = "init-integration",
            Time = TimeProvider.System,
            Delay = (wait, cancellationToken) => Task.Delay(wait, cancellationToken),
            Handler = _handler,
            OpenBrowser = _ => false,
            Jitter = () => TimeSpan.Zero,
            NewIdempotencyKey = () => Guid.NewGuid().ToString(),
        };
        var code = await Cli.RunAsync(args, host, TestContext.Current.CancellationToken, handleCtrlC: false);
        _seen.Append(output).Append(error);
        return (code, output.ToString(), error.ToString());
    }

    private static JsonNode Server()
    {
        var named = Environment.GetEnvironmentVariable("ORVANO_TEST_SERVER");
        var path = named is { Length: > 0 } ? named : Path.Combine(ConfigFileTests.RepoRoot(), ".sdk-test-server.json");
        if (!File.Exists(path))
        {
            if (named is { Length: > 0 })
            {
                Assert.Fail($"ORVANO_TEST_SERVER names {path}, which does not exist. Start tools/Orvano.SdkTestServer first.");
            }

            Assert.Skip("No .sdk-test-server.json. Start tools/Orvano.SdkTestServer to run the orvano init suite.");
        }

        return JsonNode.Parse(File.ReadAllText(path))!;
    }
}
