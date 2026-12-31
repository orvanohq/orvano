using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests.Integration;

/// <summary>
/// Config as code against a real Orvano (spec 0075, AC-26): files applied to a fresh project A, pulled, applied to a
/// fresh project B, and B pulled to the same bytes; a migration made with no file is refused until <c>db pull</c>.
/// Uses its own <c>cli_token_config</c> and skips without <c>.sdk-test-server.json</c>, like the CLI suite.
/// </summary>
[Collection(SharedTestServer.Name)]
public sealed class ConfigIntegrationTests : IDisposable
{
    private const string HookUrl = "https://hooks.example.com/orvano?token=config-hook-0075";
    private const string SecretValue = "config-secret-value-0075";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-config-integration", Guid.NewGuid().ToString("N"));
    private readonly SocketsHttpHandler _handler = new() { AllowAutoRedirect = false };
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private readonly StringBuilder _seen = new();

    public ConfigIntegrationTests() => Directory.CreateDirectory(_root);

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
    }

    [Fact]
    public async Task Files_applied_to_a_fresh_project_pull_back_and_set_up_a_second_project_the_same()
    {
        var server = Server();
        var url = server["url"]!.GetValue<string>();
        var token = server["cli_token_config"]?.GetValue<string>()
            ?? throw new InvalidOperationException("The test server file has no cli_token_config. Restart tools/Orvano.SdkTestServer.");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var first = Folder("first");

        var (code, output, error) = await RunAsync(first, "login", "--url", url, "--token", token, "--json");
        Assert.True(code == 0, error);
        var a = await NewProjectAsync(first, $"config-a-{suffix}");
        var b = await NewProjectAsync(first, $"config-b-{suffix}");
        try
        {
            // Project A from hand written files: every section an empty project can take, and one migration.
            (code, _, error) = await RunAsync(first, "link", "--project", a, "--json");
            Assert.True(code == 0, error);
            await File.WriteAllTextAsync(Path.Combine(first, "orvano.json"), """
                {
                  "version": 1,
                  "auth": {
                    "sign_in_methods": { "password": true, "magic_link": false, "passcode": false, "sign_up": true },
                    "security": { "limits": { "sign_in_per_ip": { "max": 25, "window_seconds": 60 } }, "password_min_length": 10 }
                  },
                  "platforms": [ { "type": "web", "name": "Site", "identifier": "https://app.example.com" } ],
                  "storage": { "buckets": { "avatars": { "max_file_size": 5242880, "allowed_mime_types": ["image/png"], "public": true,
                    "rules": { "read": ["any"], "create": ["users"], "update": ["owner"], "delete": ["owner"] } }, "docs": {} } },
                  "database": { "migrations": "orvano/migrations" },
                  "realtime": { "rooms": { "chat": { "join": ["users"], "send": ["label:staff"] } } },
                  "email": {
                    "topics": { "news": { "name": "News", "self_service": true } },
                    "templates": { "welcome": { "name": "Welcome", "subject": "Hi {{ name }}", "text": "Welcome, {{ name }}." } }
                  },
                  "functions": { "hello": { "runtime": "node22", "timeout_ms": 10000, "invoke": ["users"],
                    "triggers": [ { "kind": "cron", "cron": "0 * * * *", "time_zone": "Europe/Berlin" } ] } },
                  "secrets": ["STRIPE_KEY"],
                  "webhooks": [ { "url": { "env": "HOOK_URL" }, "events": ["user.created"] } ]
                }
                """, TestContext.Current.CancellationToken);
            Directory.CreateDirectory(Path.Combine(first, "orvano", "migrations"));
            await File.WriteAllTextAsync(Path.Combine(first, "orvano", "migrations", "20261214080000_notes.json"),
                """{ "operations": [ { "type": "create_table", "table": "notes" }, { "type": "add_column", "table": "notes", "column": "title", "column_type": "text" } ] }""",
                TestContext.Current.CancellationToken);

            // An unset webhook variable stops the plan before anything (AC-17).
            (code, _, error) = await RunAsync(first, "plan", "--json");
            Assert.Equal(2, code);
            Assert.Equal("cli.env_missing", Json(error)["error"]!["code"]!.GetValue<string>());
            _env["HOOK_URL"] = HookUrl;

            (code, output, error) = await RunAsync(first, "apply", "--yes", "--json");
            Assert.True(code == 0, error);
            Assert.Single(Json(output)["migrations"]!.AsArray());
            Assert.Equal(["STRIPE_KEY"], Json(output)["secrets"]!["missing"]!.AsArray().Select(n => n!.GetValue<string>()));
            (code, _, _) = await RunAsync(first, "plan", "--check", "--json");
            Assert.Equal(7, code);
            (code, _, error) = await RunAsync(first, "secrets", "set", "STRIPE_KEY", SecretValue, "--json");
            Assert.True(code == 0, error);
            (code, _, error) = await RunAsync(first, "plan", "--check", "--json");
            Assert.True(code == 0, error);

            // Pull A, then apply the pulled files to the empty B (AC-25, AC-26).
            var pulledA = Folder("pulled-a");
            (code, _, error) = await RunAsync(pulledA, "link", "--project", a, "--json");
            Assert.True(code == 0, error);
            (code, output, error) = await RunAsync(pulledA, "pull", "--json");
            Assert.True(code == 0, error);
            Assert.Equal(["WEBHOOK_URL_1"], Json(output)["env"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Single(Directory.GetFiles(Path.Combine(pulledA, "orvano", "migrations")));

            _env["WEBHOOK_URL_1"] = HookUrl;
            (code, _, error) = await RunAsync(pulledA, "link", "--project", b, "--json");
            Assert.True(code == 0, error);
            (code, output, error) = await RunAsync(pulledA, "apply", "--yes", "--json");
            Assert.True(code == 0, error);
            (code, _, error) = await RunAsync(pulledA, "secrets", "set", "STRIPE_KEY", SecretValue, "--json");
            Assert.True(code == 0, error);
            (code, _, error) = await RunAsync(pulledA, "plan", "--check", "--json");
            Assert.True(code == 0, error);

            // B pulls to the same file, and to a migration file with the same operations.
            var pulledB = Folder("pulled-b");
            (code, _, error) = await RunAsync(pulledB, "link", "--project", b, "--json");
            Assert.True(code == 0, error);
            (code, _, error) = await RunAsync(pulledB, "pull", "--json");
            Assert.True(code == 0, error);
            Assert.Equal(await File.ReadAllTextAsync(Path.Combine(pulledA, "orvano.json"), TestContext.Current.CancellationToken),
                await File.ReadAllTextAsync(Path.Combine(pulledB, "orvano.json"), TestContext.Current.CancellationToken));
            Assert.Equal(Operations(pulledA), Operations(pulledB));

            // A migration made through the endpoints, with no file, stops apply until db pull writes it (AC-16, AC-24).
            await MigrateByHandAsync(url, token, b, "Add tags by hand!");
            (code, _, error) = await RunAsync(pulledB, "apply", "--yes", "--json");
            Assert.Equal(7, code);
            Assert.Equal("cli.migrations_not_in_files", Json(error)["error"]!["code"]!.GetValue<string>());
            (code, _, error) = await RunAsync(pulledB, "db", "pull", "--json");
            Assert.True(code == 0, error);
            Assert.Contains(Directory.GetFiles(Path.Combine(pulledB, "orvano", "migrations")), f => f.EndsWith("_add_tags_by_hand.json", StringComparison.Ordinal));
            (code, _, error) = await RunAsync(pulledB, "plan", "--check", "--json");
            Assert.True(code == 0, error);

            // AC-3, AC-17, AC-28: no secret value or webhook token in any output or written file.
            var written = string.Join('\n', Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}config{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Select(File.ReadAllText));
            foreach (var secret in new[] { SecretValue, "config-hook-0075", token })
            {
                Assert.DoesNotContain(secret, _seen.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(secret, written, StringComparison.Ordinal);
            }
        }
        finally
        {
            await RunAsync(first, "projects", "delete", a, "--yes");
            await RunAsync(first, "projects", "delete", b, "--yes");
        }
    }

    private string Folder(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private async Task<string> NewProjectAsync(string folder, string name)
    {
        var (code, output, error) = await RunAsync(folder, "projects", "create", "--name", name, "--json");
        Assert.True(code == 0, error);
        return Json(output)["id"]!.GetValue<string>();
    }

    private static List<string> Operations(string folder) =>
        [.. Directory.GetFiles(Path.Combine(folder, "orvano", "migrations")).Order(StringComparer.Ordinal)
            .Select(f => JsonNode.Parse(File.ReadAllText(f))!["operations"]!.ToJsonString())];

    private static async Task MigrateByHandAsync(string url, string token, string project, string description)
    {
        using var client = new HttpClient(new SocketsHttpHandler(), disposeHandler: true) { BaseAddress = new Uri(url) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("Orvano-Project", project);
        using var planned = await client.PostAsync("/v1/db/default/migrations", new StringContent(
            $$"""{"description":"{{description}}","operations":[{"type":"create_table","table":"tags"}]}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        var body = await planned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(planned.IsSuccessStatusCode, body);
        var id = JsonNode.Parse(body)!["id"]!.GetValue<string>();
        using var applied = await client.PostAsync($"/v1/db/default/migrations/{id}/apply",
            new StringContent("""{"confirm":[]}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.True(applied.IsSuccessStatusCode, await applied.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static JsonNode Json(string text) => JsonNode.Parse(text.Trim().Split('\n')[^1])!;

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
            GetEnvironment = name => name == "ORVANO_CONFIG_DIR" ? Path.Combine(_root, "config") : _env.GetValueOrDefault(name),
            WorkingDirectory = folder,
            HomeDirectory = _root,
            MachineName = "config-integration",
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

            Assert.Skip("No .sdk-test-server.json. Start tools/Orvano.SdkTestServer to run the config as code suite.");
        }

        return JsonNode.Parse(File.ReadAllText(path))!;
    }
}
