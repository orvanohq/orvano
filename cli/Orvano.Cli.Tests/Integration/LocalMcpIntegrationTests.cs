using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Orvano.Cli.Core;
using Orvano.Wire.Api;

namespace Orvano.Cli.Tests.Integration;

/// <summary>
/// <c>orvano mcp</c> against a real Orvano (spec 0072): the built CLI, started by the C# MCP SDK's stdio transport with
/// a stored CLI login from <c>tools/Orvano.SdkTestServer</c> (its own <c>cli_token_mcp</c>, since the CLI suite logs
/// <c>cli_token</c> out). Skips without the server file, unless <c>ORVANO_TEST_SERVER</c> names it.
/// </summary>
[Collection(SharedTestServer.Name)]
public sealed partial class LocalMcpIntegrationTests : IDisposable
{
    private const string ClientTitle = "Local MCP tests";
    private const string SessionName = ClientTitle + " (orvano mcp)";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-mcp-integration", Guid.NewGuid().ToString("N"));
    private readonly SocketsHttpHandler _handler = new() { AllowAutoRedirect = false };

    public LocalMcpIntegrationTests()
    {
        Directory.CreateDirectory(Work);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Work => Path.Combine(_root, "work");

    private string ConfigFolder => Path.Combine(_root, "config");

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

    // covers: AC-4, AC-5, AC-10, AC-11, AC-12, AC-15
    [Fact]
    public async Task An_editor_gets_the_same_mcp_over_stdio_and_the_session_token_is_revoked_when_it_stops()
    {
        var (url, project, login) = await SignInAsync();
        using var api = Api(url, login, project);
        var stderr = new StringBuilder();
        string sessionId;
        var bucket = $"lmcp-{Guid.NewGuid().ToString("N")[..10]}";
        await CreateBucketAsync(api, bucket);
        var http = await IssueTwinAsync(api);
        try
        {
            await using (var stdio = await ConnectStdioAsync(stderr))
            await using (var remote = await ConnectHttpAsync(url, http.Token))
            {
                // The initialize answer, and every list, equal /mcp over HTTP for the same scopes (AC-15).
                Assert.Equal(Serialize(remote.ServerInfo), Serialize(stdio.ServerInfo));
                Assert.Equal(remote.ServerInstructions, stdio.ServerInstructions);
                Assert.Equal(Serialize(remote.ServerCapabilities), Serialize(stdio.ServerCapabilities));
                Assert.Equal(Tools(await remote.ListToolsAsync(cancellationToken: Cancel)), Tools(await stdio.ListToolsAsync(cancellationToken: Cancel)));
                Assert.Equal(Serialize(await remote.ListResourcesAsync(cancellationToken: Cancel)), Serialize(await stdio.ListResourcesAsync(cancellationToken: Cancel)));
                Assert.Equal(Serialize(await remote.ListResourceTemplatesAsync(cancellationToken: Cancel)), Serialize(await stdio.ListResourceTemplatesAsync(cancellationToken: Cancel)));
                Assert.Equal(Serialize(await remote.ListPromptsAsync(cancellationToken: Cancel)), Serialize(await stdio.ListPromptsAsync(cancellationToken: Cancel)));

                // A tool, a resource and a prompt run through /mcp.
                var overview = await stdio.CallToolAsync("get_project_overview", new Dictionary<string, object?>(), cancellationToken: Cancel);
                Assert.NotEqual(true, overview.IsError);
                Assert.Contains(project, Text(overview.Content), StringComparison.Ordinal);
                var config = await stdio.ReadResourceAsync("orvano://project/config", cancellationToken: Cancel);
                Assert.NotEmpty(config.Contents);
                var prompt = await stdio.GetPromptAsync("add_auth", new Dictionary<string, object?> { ["framework"] = "next" }, cancellationToken: Cancel);
                Assert.NotEmpty(prompt.Messages);

                // An agent's delete waits for a person (spec 0061, spec 0067).
                var delete = await stdio.CallToolAsync("delete_bucket", new Dictionary<string, object?> { ["bucket"] = bucket, ["reason"] = "Local MCP test." }, cancellationToken: Cancel);
                Assert.NotEqual(true, delete.IsError);
                Assert.Contains("pending_approval", Text(delete.Content), StringComparison.Ordinal);

                // The session token is named after the client, and holds every scope but admin.
                var session = Assert.Single(await SessionTokensAsync(api, SessionName));
                sessionId = session["id"]!.GetValue<string>();
                Assert.Equal(SessionName, session["name"]!.GetValue<string>());
                Assert.Equal(AgentScopes.All.Where(s => s != AgentScopes.Admin), session["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));
                Assert.Contains($"as agent token {sessionId}", stderr.ToString(), StringComparison.Ordinal);
            }

            // Closing the client ends the process, which revokes the token (AC-10).
            await WaitForAsync(async () => (await StatusOfAsync(api, sessionId)) == "revoked");
            Assert.Empty(await SessionTokensAsync(api, SessionName));
            AssertNoSecrets(stderr.ToString());
        }
        finally
        {
            await RevokeAsync(api, http.Id);
            await DeleteBucketAsync(api, bucket);
        }
    }

    // covers: AC-5, AC-9, AC-10, AC-11, AC-16
    [Fact]
    public async Task Revoking_the_session_token_answers_the_next_request_and_ends_the_process_with_3()
    {
        var (_, project, login) = await SignInAsync();
        var (url, _, _) = Server();
        using var api = Api(url, login, project);
        using var process = Start();
        var stdout = new List<string>();

        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw-tests","title":"Raw stdio tests","version":"1.0.0"}}}""".AsMemory(), Cancel);
        await process.StandardInput.FlushAsync(Cancel);
        stdout.Add(await ReadLineAsync(process));
        Assert.Equal("2025-06-18", JsonNode.Parse(stdout[^1])!["result"]!["protocolVersion"]!.GetValue<string>());
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), Cancel);
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""".AsMemory(), Cancel);
        await process.StandardInput.FlushAsync(Cancel);
        stdout.Add(await ReadLineAsync(process));
        Assert.NotEmpty(JsonNode.Parse(stdout[^1])!["result"]!["tools"]!.AsArray());

        var session = Assert.Single(await SessionTokensAsync(api, "Raw stdio tests (orvano mcp)"));
        await RevokeAsync(api, session["id"]!.GetValue<string>());

        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""".AsMemory(), Cancel);
        await process.StandardInput.FlushAsync(Cancel);
        stdout.Add(await ReadLineAsync(process));
        var refused = JsonNode.Parse(stdout[^1])!;
        Assert.Equal(2, refused["id"]!.GetValue<int>());
        Assert.Equal("agent_token.revoked", refused["error"]!["data"]!["code"]!.GetValue<string>());

        await process.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        Assert.Equal(3, process.ExitCode);
        var rest = await process.StandardOutput.ReadToEndAsync(Cancel);
        Assert.Empty(rest.Trim());
        var stderr = await process.StandardError.ReadToEndAsync(Cancel);
        Assert.Contains("This session's agent token was revoked.", stderr, StringComparison.Ordinal);
        Assert.Empty(await SessionTokensAsync(api, "Raw stdio tests (orvano mcp)"));
        AssertNoSecrets(string.Join("\n", stdout) + stderr);
    }

    // covers: AC-17
    [Fact]
    public async Task Dry_run_checks_the_setup_against_the_server_and_issues_nothing()
    {
        var (url, project, login) = await SignInAsync();
        using var api = Api(url, login, project);
        var before = (await SessionTokensAsync(api, "orvano mcp", all: true)).Count;

        var (code, output, error) = await RunAsync("mcp", "--dry-run", "--json");

        Assert.True(code == 0, error);
        var result = JsonNode.Parse(output)!;
        Assert.False(result["issued"]!.GetValue<bool>());
        Assert.Equal(project, result["project"]!["id"]!.GetValue<string>());
        Assert.Equal(17, result["agent_token"]!["scopes"]!.AsArray().Count);
        Assert.Equal(before, (await SessionTokensAsync(api, "orvano mcp", all: true)).Count);
    }

    private async Task<(string Url, string Project, string Login)> SignInAsync()
    {
        var (url, project, login) = Server();
        var (code, _, error) = await RunAsync("login", "--url", url, "--token", login, "--json");
        Assert.True(code == 0, error);
        (code, _, error) = await RunAsync("link", "--project", project, "--json");
        Assert.True(code == 0, error);
        return (url, project, login);
    }

    private async Task<McpClient> ConnectStdioAsync(StringBuilder stderr)
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "orvano",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "orvano.dll"), "mcp"],
            WorkingDirectory = Work,
            EnvironmentVariables = Environment(),
            StandardErrorLines = line =>
            {
                lock (stderr)
                {
                    stderr.AppendLine(line);
                }
            },
            ShutdownTimeout = TimeSpan.FromSeconds(10),
        });
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "local-mcp-tests", Title = ClientTitle, Version = "1.0.0" },
        }, loggerFactory: null, Cancel);
    }

    private async Task<McpClient> ConnectHttpAsync(string url, string token)
    {
        var client = new HttpClient(_handler, disposeHandler: false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(url + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "orvano-http",
        }, client, loggerFactory: null, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "local-mcp-tests-http", Version = "1.0.0" },
        }, loggerFactory: null, Cancel);
    }

    private Process Start()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "orvano.dll"));
        start.ArgumentList.Add("mcp");
        foreach (var (name, value) in Environment())
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start orvano mcp.");
    }

    // The child reads this test's config folder only: no ambient ORVANO_* setting reaches it.
    private Dictionary<string, string?> Environment() => new(StringComparer.Ordinal)
    {
        ["ORVANO_CONFIG_DIR"] = ConfigFolder,
        ["ORVANO_TOKEN"] = null,
        ["ORVANO_URL"] = null,
        ["ORVANO_PROJECT"] = null,
        ["CI"] = null,
    };

    private static async Task<string> ReadLineAsync(Process process) =>
        await process.StandardOutput.ReadLineAsync(Cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancel)
        ?? throw new InvalidOperationException("orvano mcp closed stdout.");

    private HttpClient Api(string url, string login, string project)
    {
        var client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = new Uri(url) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login);
        client.DefaultRequestHeaders.Add("Orvano-Project", project);
        return client;
    }

    private static async Task CreateBucketAsync(HttpClient api, string name)
    {
        using var created = await api.PostAsJsonAsync("/v1/storage/buckets", new JsonObject { ["name"] = name }, Cancel);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Cancel));
    }

    private static async Task DeleteBucketAsync(HttpClient api, string name)
    {
        using var deleted = await api.DeleteAsync($"/v1/storage/buckets/{name}", Cancel);
    }

    private static async Task<(string Id, string Token)> IssueTwinAsync(HttpClient api)
    {
        var scopes = new JsonArray([.. AgentScopes.All.Where(s => s != AgentScopes.Admin).Select(s => (JsonNode)JsonValue.Create(s))]);
        using var issued = await api.PostAsJsonAsync("/v1/agent_tokens", new JsonObject { ["name"] = "Local MCP HTTP twin", ["scopes"] = scopes, ["expires_in_seconds"] = 3600 }, Cancel);
        var body = JsonNode.Parse(await issued.Content.ReadAsStringAsync(Cancel))!;
        Assert.True(issued.StatusCode == HttpStatusCode.Created, body.ToJsonString());
        return (body["id"]!.GetValue<string>(), body["token"]!.GetValue<string>());
    }

    private static async Task RevokeAsync(HttpClient api, string id)
    {
        using var revoked = await api.DeleteAsync($"/v1/agent_tokens/{id}", Cancel);
        Assert.True(revoked.IsSuccessStatusCode, await revoked.Content.ReadAsStringAsync(Cancel));
    }

    // The tokens orvano mcp issued under this name: live ones, or with all, every one.
    private static async Task<List<JsonNode>> SessionTokensAsync(HttpClient api, string name, bool all = false)
    {
        var page = JsonNode.Parse(await api.GetStringAsync(all ? "/v1/agent_tokens?status=all&limit=200" : "/v1/agent_tokens?limit=200", Cancel))!;
        return [.. page["data"]!.AsArray().Select(t => t!).Where(t => t["name"]!.GetValue<string>() == name && (all || t["status"]!.GetValue<string>() == "live"))];
    }

    private static async Task<string?> StatusOfAsync(HttpClient api, string id)
    {
        var page = JsonNode.Parse(await api.GetStringAsync("/v1/agent_tokens?status=all&limit=200", Cancel))!;
        return page["data"]!.AsArray().FirstOrDefault(t => t!["id"]!.GetValue<string>() == id)?["status"]?.GetValue<string>();
    }

    private static string[] Tools(IEnumerable<McpClientTool> tools) =>
        [.. tools.Select(t => JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions)).Order(StringComparer.Ordinal)];

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(T)));

    private static string Text(IEnumerable<ContentBlock> content) => string.Concat(content.OfType<TextContentBlock>().Select(c => c.Text));

    private static void AssertNoSecrets(string text) => Assert.DoesNotMatch(Secret(), text);

    [GeneratedRegex("or[alk]_[0-9a-z]{48}")]
    private static partial Regex Secret();

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the session token to be revoked.");
            await Task.Delay(200, Cancel);
        }
    }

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
            GetEnvironment = name => name == "ORVANO_CONFIG_DIR" ? ConfigFolder : null,
            WorkingDirectory = Work,
            HomeDirectory = _root,
            MachineName = "mcp-integration",
            Time = TimeProvider.System,
            Delay = (wait, cancellationToken) => Task.Delay(wait, cancellationToken),
            Handler = _handler,
            OpenBrowser = _ => false,
            Jitter = () => TimeSpan.Zero,
            NewIdempotencyKey = () => Guid.NewGuid().ToString(),
            OpenStandardInput = () => new MemoryStream(),
        };
        var code = await Cli.RunAsync(args, host, Cancel, handleCtrlC: false);
        return (code, output.ToString(), error.ToString());
    }

    private static (string Url, string Project, string Login) Server()
    {
        var named = System.Environment.GetEnvironmentVariable("ORVANO_TEST_SERVER");
        var path = named is { Length: > 0 } ? named : Path.Combine(RepoRoot(), ".sdk-test-server.json");
        if (!File.Exists(path))
        {
            if (named is { Length: > 0 })
            {
                Assert.Fail($"ORVANO_TEST_SERVER names {path}, which does not exist. Start tools/Orvano.SdkTestServer first.");
            }

            Assert.Skip("No .sdk-test-server.json. Start tools/Orvano.SdkTestServer to run the orvano mcp suite.");
        }

        var server = JsonNode.Parse(File.ReadAllText(path))!;
        return (server["url"]!.GetValue<string>(), server["project"]!.GetValue<string>(),
            server["cli_token_mcp"]?.GetValue<string>() ?? throw new InvalidOperationException("The test server file has no cli_token_mcp. Restart tools/Orvano.SdkTestServer."));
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
