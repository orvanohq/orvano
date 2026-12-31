using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests.Integration;

/// <summary>
/// The CLI against a real Orvano (spec 0031, AC-19): <c>tools/Orvano.SdkTestServer</c> writes
/// <c>.sdk-test-server.json</c> with a CLI token minted through the device flow. Without the file the suite skips,
/// unless <c>ORVANO_TEST_SERVER</c> names it, as CI does, and then a missing file fails.
/// </summary>
[Collection(SharedTestServer.Name)]
public sealed class CliIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-cli-integration", Guid.NewGuid().ToString("N"));
    private readonly SocketsHttpHandler _handler = new() { AllowAutoRedirect = false };

    public CliIntegrationTests()
    {
        Directory.CreateDirectory(Work);
    }

    private string Work => Path.Combine(_root, "work");

    private string Migrations => Path.Combine(Work, "orvano", "migrations");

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
    public async Task Sign_in_link_migrate_and_sign_out_against_a_real_server()
    {
        var server = Server();
        var url = server["url"]!.GetValue<string>();
        var project = server["project"]!.GetValue<string>();
        var token = server["cli_token"]?.GetValue<string>() ?? throw new InvalidOperationException("The test server file has no cli_token. Restart tools/Orvano.SdkTestServer.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var table = $"cli_{suffix}";

        // login --token and whoami (AC-12, AC-13).
        var (code, output, error) = await RunAsync("login", "--url", url, "--token", token, "--json");
        Assert.True(code == 0, error);
        Assert.Equal(url, Json(output)["url"]!.GetValue<string>());
        (code, output, error) = await RunAsync("whoami", "--json");
        Assert.True(code == 0, error);
        Assert.Equal("admin@sdk-tests.localhost", Json(output)["account"]!["email"]!.GetValue<string>());
        Assert.Equal("cli", Json(output)["session"]!["kind"]!.GetValue<string>());

        // link (AC-14).
        (code, output, error) = await RunAsync("link", "--project", project, "--json");
        Assert.True(code == 0, error);
        Assert.Equal(project, Json(output)["project"]!["id"]!.GetValue<string>());

        // types --out writes exactly what schema.types answers, and its notes types are what the Next.js sample
        // commits (spec 0036, AC-16). Other tests in this class may leave tables of their own in the shared project
        // (an agent's drop waits for a person), so only the notes parts are compared with the committed file.
        (code, output, error) = await RunAsync("types", "--lang", "ts", "--out", "orvano-types.ts");
        Assert.True(code == 0, error);
        Assert.StartsWith("Wrote ", output, StringComparison.Ordinal);
        var written = await File.ReadAllTextAsync(Path.Combine(Work, "orvano-types.ts"), TestContext.Current.CancellationToken);
        (code, output, error) = await RunAsync("types", "--lang", "ts", "--json");
        Assert.True(code == 0, error);
        Assert.Equal(Json(output)["content"]!.GetValue<string>(), written);
        var committed = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "examples/next/orvano-types.ts"), TestContext.Current.CancellationToken);
        foreach (var part in NotesParts(committed))
        {
            Assert.Contains(part, written, StringComparison.Ordinal);
        }

        // new, then status shows it pending (AC-15, AC-16).
        (code, output, error) = await RunAsync("db", "migrate", "new", $"{table}_create", "--json");
        Assert.True(code == 0, error);
        var created = Json(output)["path"]!.GetValue<string>();
        await File.WriteAllTextAsync(created, $$"""
            {"operations":[{"type":"create_table","table":"{{table}}"},{"type":"add_column","table":"{{table}}","column":"title","column_type":"text"}]}
            """, TestContext.Current.CancellationToken);
        (code, output, error) = await RunAsync("db", "migrate", "status", "--json");
        Assert.True(code == 0, error);
        Assert.Equal("pending", Mine(Json(output), table).Single()["state"]!.GetValue<string>());

        // With no terminal and no --yes, up applies nothing and shows the plan (spec 0104, AC-1).
        (code, output, error) = await RunAsync("db", "migrate", "up", "--json");
        Assert.Equal(8, code);
        Assert.Equal("", output);
        var refused = Json(error)["error"]!;
        Assert.Equal("cli.confirmation_required", refused["code"]!.GetValue<string>());
        Assert.Equal("Run orvano db migrate up --yes", refused["hint"]!.GetValue<string>());
        Assert.Contains($"Create table {table}", refused["plan"]!["pending"]![0]!["changes"]!.AsArray().Select(c => c!["text"]!.GetValue<string>()));
        (code, output, error) = await RunAsync("db", "migrate", "status", "--json");
        Assert.True(code == 0, error);
        Assert.Equal("pending", Mine(Json(output), table).Single()["state"]!.GetValue<string>());

        // up applies it (AC-17).
        (code, output, error) = await RunAsync("db", "migrate", "up", "--yes", "--json");
        Assert.True(code == 0, error);
        var applied = Assert.Single(Json(output)["applied"]!.AsArray());
        Assert.Equal(Path.GetFileName(created), applied!["file"]!.GetValue<string>());
        Assert.NotNull(applied["version"]);

        // A drop is refused without --confirm, then applied with it.
        await File.WriteAllTextAsync(Path.Combine(Migrations, $"29991231235959_{table}_drop.json"),
            $$"""{"operations":[{"type":"drop_column","table":"{{table}}","column":"title"}]}""", TestContext.Current.CancellationToken);
        (code, _, error) = await RunAsync("db", "migrate", "up", "--yes", "--json");
        Assert.Equal(8, code);
        Assert.Equal($"Run orvano db migrate up --yes --confirm {table}.title", Json(error)["error"]!["hint"]!.GetValue<string>());
        (code, output, error) = await RunAsync("db", "migrate", "up", "--yes", "--confirm", $"{table}.title", "--json");
        Assert.True(code == 0, error);
        Assert.Single(Json(output)["applied"]!.AsArray());

        // An out of order file and a remote only migration.
        await File.WriteAllTextAsync(Path.Combine(Migrations, $"20000101000000_{table}_late.json"),
            $$"""{"operations":[{"type":"create_table","table":"{{table}}_late"}]}""", TestContext.Current.CancellationToken);
        File.Delete(created);
        (code, output, error) = await RunAsync("db", "migrate", "status", "--json");
        Assert.True(code == 0, error);
        var status = Json(output);
        var late = Mine(status, table).Single(f => f["file"]!.GetValue<string>().EndsWith("_late.json", StringComparison.Ordinal));
        Assert.Equal("pending", late["state"]!.GetValue<string>());
        Assert.True(late["out_of_order"]!.GetValue<bool>());
        Assert.Contains(status["remote_only"]!.AsArray(), r => r!["description"]?.GetValue<string>() == Path.GetFileNameWithoutExtension(created));
        (code, output, error) = await RunAsync("db", "migrate", "up", "--yes", "--json");
        Assert.True(code == 0, error);
        Assert.True(Json(output)["applied"]![0]!["out_of_order"]!.GetValue<bool>());

        // db rows on the server's notes table, as the admin through the management twins (spec 0032, AC-23).
        (code, output, error) = await RunAsync("db", "rows", "insert", "notes", "--data", $$"""[{"title":"{{suffix}} a"},{"title":"{{suffix}} b","done":true}]""", "--json");
        Assert.True(code == 0, error);
        var first = Json(output)["data"]![0]!["id"]!.GetValue<string>();
        (code, output, error) = await RunAsync("db", "rows", "list", "notes", "--filter", $"title.contains.{suffix},done.eq.true", "--select", "title", "--all", "--json");
        Assert.True(code == 0, error);
        Assert.Equal([$"{suffix} b"], Json(output)["data"]!.AsArray().Select(r => r!["title"]!.GetValue<string>()));
        (code, output, error) = await RunAsync("db", "rows", "update", "notes", first, "--data", """{"done":true}""", "--json");
        Assert.True(code == 0, error);
        Assert.True(Json(output)["row"]!["done"]!.GetValue<bool>());
        (code, _, error) = await RunAsync("db", "rows", "delete", "notes", first, "--json");
        Assert.True(code == 0, error);
        (code, _, _) = await RunAsync("db", "rows", "get", "notes", first, "--json");
        Assert.Equal(5, code);

        // A generated command makes a bucket, storage cp sends a file above 10 MiB over tus and reads it back, sign
        // links it, rm deletes it, and logs and context see the work (spec 0070, AC-5, AC-15 to AC-20, AC-22).
        var bucket = $"cli{suffix}";
        (code, output, error) = await RunAsync("storage", "buckets", "create", "--name", bucket, "--max-file-size", "52428800", "--json");
        Assert.True(code == 0, error);
        Assert.Equal(bucket, Json(output)["name"]!.GetValue<string>());
        var bytes = new byte[11 * 1024 * 1024 + 5];
        new Random(70).NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(Work, "big.bin"), bytes, TestContext.Current.CancellationToken);
        (code, output, error) = await RunAsync("storage", "cp", "big.bin", $"{bucket}:data/", "--json");
        Assert.True(code == 0, error);
        var file = Json(output)["files"]![0]!;
        Assert.Equal("data/big.bin", file["name"]!.GetValue<string>());
        Assert.Equal(bytes.Length, file["size"]!.GetValue<long>());
        (code, output, error) = await RunAsync("storage", "ls", $"{bucket}:data/", "--json");
        Assert.True(code == 0, error);
        Assert.Contains(Json(output)["data"]!.AsArray(), e => e!["name"]?.GetValue<string>() == "big.bin");
        Directory.CreateDirectory(Path.Combine(Work, "down"));
        (code, _, error) = await RunAsync("storage", "cp", $"{bucket}:data/big.bin", "down", "--json");
        Assert.True(code == 0, error);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Work, "down", "big.bin"), TestContext.Current.CancellationToken));
        Assert.Equal(["big.bin"], Directory.GetFiles(Path.Combine(Work, "down")).Select(Path.GetFileName));
        (code, output, error) = await RunAsync("storage", "sign", $"{bucket}:data/big.bin", "--expires-in", "60", "--json");
        Assert.True(code == 0, error);
        using (var http = new HttpClient())
        {
            var signed = await http.GetByteArrayAsync(Json(output)["url"]!.GetValue<string>(), TestContext.Current.CancellationToken);
            Assert.Equal(bytes.Length, signed.Length);
        }

        (code, _, error) = await RunAsync("storage", "rm", $"{bucket}:data/big.bin", "--json");
        Assert.Equal(8, code);
        Assert.Equal("cli.confirmation_required", Json(error)["error"]!["code"]!.GetValue<string>());
        (code, output, error) = await RunAsync("storage", "rm", $"{bucket}:data/big.bin", "--yes", "--json");
        Assert.True(code == 0, error);
        Assert.Equal(file["id"]!.GetValue<string>(), Json(output)["deleted"]![0]!["id"]!.GetValue<string>());

        (code, output, error) = await RunAsync("logs", "--service", "api", "--since", "10m", "--search", "uploads", "--limit", "200", "--json");
        Assert.True(code == 0, error);
        Assert.Contains(Json(output)["data"]!.AsArray(), e => e!["method"]?.GetValue<string>() == "PATCH");
        (code, output, error) = await RunAsync("context", "--json");
        Assert.True(code == 0, error);
        Assert.Contains(Json(output)["buckets"]!.AsArray(), b => b!["name"]?.GetValue<string>() == bucket);
        Assert.DoesNotContain(token, output, StringComparison.Ordinal);

        // A secret field is refused inline and nothing is sent; the generated delete needs --yes (AC-6, AC-11).
        (code, _, error) = await RunAsync("email", "smtp", "update", "--data", """{"password":"inline"}""", "--json");
        Assert.Equal(6, code);
        Assert.Equal("cli.input_invalid", Json(error)["error"]!["code"]!.GetValue<string>());
        (code, _, _) = await RunAsync("storage", "buckets", "delete", bucket, "--json");
        Assert.Equal(8, code);
        (code, _, error) = await RunAsync("storage", "buckets", "delete", bucket, "--yes", "--json");
        Assert.True(code == 0, error);

        // logout revokes, then whoami is signed out (AC-13).
        (code, output, error) = await RunAsync("logout", "--json");
        Assert.True(code == 0, error);
        Assert.True(Json(output)["revoked"]!.GetValue<bool>());
        (code, _, _) = await RunAsync("whoami", "--json");
        Assert.Equal(3, code);
    }

    [Fact]
    public async Task An_agent_token_links_its_project_migrates_and_revokes_itself_against_a_real_server()
    {
        var server = Server();
        var url = server["url"]!.GetValue<string>();
        var project = server["project"]!.GetValue<string>();
        var token = server["agent_token_cli"]?.GetValue<string>() ?? throw new InvalidOperationException("The test server file has no agent_token_cli. Restart tools/Orvano.SdkTestServer.");
        var table = $"agent_{Guid.NewGuid().ToString("N")[..10]}";

        // login --token and whoami show the agent (spec 0033, AC-23).
        var (code, output, error) = await RunAsync("login", "--url", url, "--token", token, "--json");
        Assert.True(code == 0, error);
        Assert.Equal("agent", Json(output)["kind"]!.GetValue<string>());
        (code, output, error) = await RunAsync("whoami", "--json");
        Assert.True(code == 0, error);
        Assert.Equal("CLI tests", Json(output)["agent"]!["name"]!.GetValue<string>());

        // link with no project links the token's own.
        (code, output, error) = await RunAsync("link", "--json");
        Assert.True(code == 0, error);
        Assert.Equal(project, Json(output)["project"]!["id"]!.GetValue<string>());

        // The agent applies an additive migration, but one that drops data waits for a person's approval (spec 0061).
        Directory.CreateDirectory(Migrations);
        await File.WriteAllTextAsync(Path.Combine(Migrations, $"29991231235958_{table}.json"),
            $$"""{"operations":[{"type":"create_table","table":"{{table}}"},{"type":"add_column","table":"{{table}}","column":"title","column_type":"text"}]}""",
            TestContext.Current.CancellationToken);
        (code, output, error) = await RunAsync("db", "migrate", "up", "--yes", "--json");
        Assert.True(code == 0, error);
        Assert.Single(Json(output)["applied"]!.AsArray());
        await File.WriteAllTextAsync(Path.Combine(Migrations, $"29991231235959_{table}_drop.json"),
            $$"""{"operations":[{"type":"drop_column","table":"{{table}}","column":"title"}]}""", TestContext.Current.CancellationToken);
        (code, _, error) = await RunAsync("db", "migrate", "up", "--yes", "--confirm", $"{table}.title", "--reason", "The title moved to the body.", "--json");
        Assert.Equal(10, code);
        var waiting = Json(error)["error"]!;
        Assert.Equal("cli.approval_pending", waiting["code"]!.GetValue<string>());
        Assert.StartsWith("apr_", waiting["pending"]!["pending_approval"]!["id"]!.GetValue<string>(), StringComparison.Ordinal);

        // agent-tokens needs a person.
        (code, _, error) = await RunAsync("agent-tokens", "list", "--json");
        Assert.Equal(4, code);
        Assert.Equal("cli.agent_token_not_allowed", Json(error)["error"]!["code"]!.GetValue<string>());

        // logout revokes the token, then it is refused (exit 3).
        (code, output, error) = await RunAsync("logout", "--json");
        Assert.True(code == 0, error);
        Assert.True(Json(output)["revoked"]!.GetValue<bool>());
        (code, _, error) = await RunAsync("login", "--url", url, "--token", token, "--json");
        Assert.Equal(3, code);
        Assert.Equal("agent_token.revoked", Json(error)["error"]!["code"]!.GetValue<string>());
    }

    private static IEnumerable<JsonNode> Mine(JsonNode status, string table) =>
        status["migrations"]!.AsArray().Select(f => f!).Where(f => f["file"]!.GetValue<string>().Contains(table, StringComparison.Ordinal));

    // The notes table's block in Database and its three aliases, from a generated TypeScript types file.
    private static string[] NotesParts(string text)
    {
        var start = text.IndexOf("    notes: {\n", StringComparison.Ordinal);
        var end = text.IndexOf("\n    };\n", start, StringComparison.Ordinal) + "\n    };\n".Length;
        var aliases = text.IndexOf("/** A row of `notes`. */", StringComparison.Ordinal);
        var aliasesEnd = text.IndexOf("[\"update\"];\n", aliases, StringComparison.Ordinal) + "[\"update\"];\n".Length;
        Assert.True(start >= 0 && aliases >= 0, "The committed types file has no notes table.");
        return [text[start..end], text[aliases..aliasesEnd]];
    }

    private static JsonNode Json(string text) => JsonNode.Parse(text.Trim().Split('\n')[^1])!;

    private async Task<(int Code, string Out, string Error)> RunAsync(params string[] args)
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
            WorkingDirectory = Work,
            HomeDirectory = _root,
            MachineName = "cli-integration",
            Time = TimeProvider.System,
            Delay = (wait, cancellationToken) => Task.Delay(wait, cancellationToken),
            Handler = _handler,
            OpenBrowser = _ => false,
            Jitter = () => TimeSpan.Zero,
            NewIdempotencyKey = () => Guid.NewGuid().ToString(),
        };
        var code = await Cli.RunAsync(args, host, TestContext.Current.CancellationToken, handleCtrlC: false);
        return (code, output.ToString(), error.ToString());
    }

    private static JsonNode Server()
    {
        var named = Environment.GetEnvironmentVariable("ORVANO_TEST_SERVER");
        var path = named is { Length: > 0 } ? named : Path.Combine(RepoRoot(), ".sdk-test-server.json");
        if (!File.Exists(path))
        {
            if (named is { Length: > 0 })
            {
                Assert.Fail($"ORVANO_TEST_SERVER names {path}, which does not exist. Start tools/Orvano.SdkTestServer first.");
            }

            Assert.Skip("No .sdk-test-server.json. Start tools/Orvano.SdkTestServer to run the CLI integration suite.");
        }

        return JsonNode.Parse(File.ReadAllText(path))!;
    }

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        return root;
    }
}
