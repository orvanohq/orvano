// Arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0069 through the real MCP client: resources and prompts, by scope and by the issuer's live role, the refusals,
/// the docs tools, and a scan of everything an agent can read this way for planted secrets.
/// </summary>
public sealed class McpResourcePromptTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] AllScopes =
    [
        ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.EmailRead, ApiScopes.EmailWrite, ApiScopes.FunctionsRead, ApiScopes.FunctionsWrite,
        ApiScopes.LogsRead, ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite, ApiScopes.DatabaseRead,
        ApiScopes.DatabaseWrite, ApiScopes.RealtimeRead, "admin",
    ];

    private const string RequestId = "req_01jf0000000000000000000000";

    private static async Task<string> ReadAsync(McpClient mcp, string uri)
    {
        var result = await mcp.ReadResourceAsync(uri, cancellationToken: Cancel);
        var content = Assert.IsType<TextResourceContents>(Assert.Single(result.Contents));
        return content.Text;
    }

    // The client puts its own prefix before the server's message.
    private static string Said(McpProtocolException refused) => refused.Message.StartsWith(RemotePrefix, StringComparison.Ordinal)
        ? refused.Message[RemotePrefix.Length..] : refused.Message;

    private const string RemotePrefix = "Request failed (remote): ";

    private static async Task<McpProtocolException> RefusedAsync(Func<Task> call) => await Assert.ThrowsAsync<McpProtocolException>(call);

    private static Task<GetPromptResult> PromptAsync(McpClient mcp, string name, Dictionary<string, object?>? arguments = null) =>
        mcp.GetPromptAsync(name, arguments, cancellationToken: Cancel).AsTask();

    private static string TextOf(GetPromptResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Messages).Content).Text;

    // covers: AC-1, AC-2, AC-3, AC-4, AC-5, AC-9, AC-10, AC-11, AC-13, AC-14, AC-20, AC-25
    [Fact]
    public async Task An_agent_lists_and_reads_every_resource_gets_every_prompt_and_searches_the_docs()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await SetUpAsync(client, admin);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: AllScopes, name: "Reader");
        await using var mcp = await host.McpAsync(token, Cancel);

        // AC-1: the three capabilities, no subscriptions and no change notices.
        var capabilities = mcp.ServerCapabilities;
        Assert.NotNull(capabilities.Tools);
        Assert.False(capabilities.Resources!.Subscribe ?? false);
        Assert.False(capabilities.Resources.ListChanged ?? false);
        Assert.False(capabilities.Prompts!.ListChanged ?? false);
        Assert.Contains("orvano://project/config", mcp.ServerInstructions ?? "", StringComparison.Ordinal);
        Assert.InRange((mcp.ServerInstructions ?? "").Length, 1, 1000);

        // AC-2: the fixed resources, then one entry per docs page, and the docs template.
        var resources = await mcp.ListResourcesAsync(cancellationToken: Cancel);
        Assert.Equal(["orvano://project/config", "orvano://databases", "orvano://events"], resources.Take(3).Select(r => r.Uri));
        // Spec 0078, AC-21: the skills follow the docs pages.
        var pages = resources.Skip(3).Where(r => !r.Uri.StartsWith("orvano://skills/", StringComparison.Ordinal)).ToList();
        Assert.Contains(pages, r => r.Uri == "orvano://docs/start/mcp" && r.MimeType == "text/markdown" && !string.IsNullOrEmpty(r.Description));
        Assert.All(pages, r => Assert.StartsWith("orvano://docs/", r.Uri, StringComparison.Ordinal));
        Assert.Equal(11, resources.Skip(3 + pages.Count).Count(r => r.Uri.StartsWith("orvano://skills/orvano-", StringComparison.Ordinal)));
        Assert.Equal(["orvano://databases/{database}/schema", "orvano://docs/{slug}", "orvano://skills/{name}"], (await mcp.ListResourceTemplatesAsync(cancellationToken: Cancel)).Select(t => t.UriTemplate));

        // AC-4, spec 0075 AC-27: the config in orvano.json's format, secrets by name only and the webhook by origin.
        using (var config = JsonDocument.Parse(await ReadAsync(mcp, "orvano://project/config")))
        {
            var root = config.RootElement;
            Assert.Equal("orvano.config/1", root.GetProperty("format").GetString());
            Assert.Equal(project, root.GetProperty("project").GetProperty("id").GetString());
            var file = root.GetProperty("config");
            Assert.Equal("orvano/migrations", file.GetProperty("database").GetProperty("migrations").GetString());
            Assert.True(file.GetProperty("storage").GetProperty("buckets").TryGetProperty("photos", out _));
            Assert.True(file.GetProperty("functions").TryGetProperty("hello", out var hello));
            Assert.Equal(JsonValueKind.Array, hello.GetProperty("triggers").ValueKind);
            Assert.Equal(["PLANTED"], file.GetProperty("secrets").EnumerateArray().Select(n => n.GetString()));
            Assert.Equal("https://hooks.example.com/…", file.GetProperty("webhooks")[0].GetProperty("url").GetString());
            Assert.True(file.GetProperty("email").GetProperty("templates").TryGetProperty("welcome", out _));
            Assert.True(file.GetProperty("auth").GetProperty("sign_in_methods").TryGetProperty("password", out _));
            // An agent never reaches the person only settings; they are listed, nothing else is.
            Assert.Equal(["auth.security", "auth.oauth_providers", "platforms"],
                root.GetProperty("omitted").EnumerateArray().Select(o => o.GetProperty("section").GetString()));
        }

        // AC-3, spec 0094 AC-22: the databases as list_databases answers them, and one database's schema as schema.get answers it.
        using (var databases = JsonDocument.Parse(await ReadAsync(mcp, "orvano://databases")))
        {
            Assert.Equal(["default"], databases.RootElement.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("name").GetString()));
        }

        using (var schema = JsonDocument.Parse(await ReadAsync(mcp, "orvano://databases/default/schema")))
        {
            Assert.Contains(schema.RootElement.GetProperty("tables").EnumerateArray(), t => t.GetProperty("name").GetString() == "notes");
        }

        foreach (var missing in new[] { "orvano://databases/nowhere/schema", "orvano://databases/Not%20A%20Name/schema" })
        {
            var refused = await RefusedAsync(() => ReadAsync(mcp, missing));
            Assert.Equal(McpErrorCode.ResourceNotFound, refused.ErrorCode);
            Assert.StartsWith("No database ", Said(refused), StringComparison.Ordinal);
        }

        // AC-5: deliverable events only.
        using (var events = JsonDocument.Parse(await ReadAsync(mcp, "orvano://events")))
        {
            var types = events.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
            Assert.Contains("db.row.created", types);
            Assert.DoesNotContain("account.created", types);
            Assert.Contains("realtime", events.RootElement.GetProperty("receive").GetString(), StringComparison.Ordinal);
        }

        // AC-6, AC-9: a docs page, plain markdown with its links turned into resources.
        var page = await ReadAsync(mcp, "orvano://docs/start/mcp");
        Assert.StartsWith("# ", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<Sample", page, StringComparison.Ordinal);
        Assert.Equal(page, await ReadAsync(mcp, "orvano://docs/start%2Fmcp"));

        // AC-10, AC-11: the docs tools.
        var tools = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).ToList();
        Assert.Contains("search_docs", tools);
        Assert.Contains("get_doc", tools);
        var search = await mcp.CallToolAsync("search_docs", new Dictionary<string, object?> { ["q"] = "row level security permissions" }, cancellationToken: Cancel);
        Assert.False(search.IsError, search.Text());
        var hits = search.Structured().GetProperty("results");
        Assert.Equal("database/permissions", hits[0].GetProperty("slug").GetString());
        Assert.Equal("orvano://docs/database/permissions", hits[0].GetProperty("uri").GetString());
        var doc = await mcp.CallToolAsync("get_doc", new Dictionary<string, object?> { ["slug"] = "database/permissions" }, cancellationToken: Cancel);
        Assert.False(doc.IsError, doc.Text());
        Assert.StartsWith("# ", doc.Structured().GetProperty("markdown").GetString(), StringComparison.Ordinal);
        var empty = await mcp.CallToolAsync("search_docs", new Dictionary<string, object?> { ["q"] = "kubernetes helm" }, cancellationToken: Cancel);
        Assert.Equal(0, empty.Structured().GetProperty("results").GetArrayLength());

        // AC-13, AC-14: the prompts, with no scope line for a token that holds every scope they need.
        var prompts = await mcp.ListPromptsAsync(cancellationToken: Cancel);
        Assert.Equal(["add_auth", "debug_request", "design_schema", "scaffold_app"], prompts.Select(p => p.Name));
        var scaffold = await PromptAsync(mcp, "scaffold_app", new() { ["framework"] = "next", ["idea"] = "A recipe box." });
        Assert.Equal(Role.User, Assert.Single(scaffold.Messages).Role);
        Assert.StartsWith("Build a Next.js app on this Orvano project. The idea: A recipe box.", TextOf(scaffold), StringComparison.Ordinal);
        foreach (var (name, arguments) in new (string, Dictionary<string, object?>)[]
        {
            ("add_auth", new() { ["framework"] = "flutter", ["methods"] = "google, passcode" }),
            ("design_schema", new() { ["idea"] = "Recipes with photos." }),
            ("debug_request", new() { ["request_id"] = RequestId }),
        })
        {
            Assert.DoesNotContain("This token lacks", TextOf(await PromptAsync(mcp, name, arguments)), StringComparison.Ordinal);
        }
    }

    // covers: AC-9, AC-10, AC-11, AC-12
    [Fact]
    public async Task The_docs_endpoints_answer_a_viewer_and_any_agent_of_the_project_and_refuse_a_key()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/docs", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        var slugs = list.GetProperty("data").EnumerateArray().Select(p => p.GetProperty("slug").GetString()!).ToList();
        Assert.Equal(slugs.Order(StringComparer.Ordinal), slugs);
        Assert.Contains("start/mcp-resources-prompts", slugs);
        var page = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/docs/page?slug=start/mcp", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.StartsWith("# MCP server", page.GetProperty("markdown").GetString(), StringComparison.Ordinal);

        // An agent needs no scope for the docs: one holding only storage.read searches them.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead], name: "Docs");
        var found = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/docs/search?q=row%20level%20security%20permissions", agent), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("database/permissions", found.GetProperty("results")[0].GetProperty("slug").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/docs/page?slug=start/nope", agent), Cancel), HttpStatusCode.NotFound, "docs.page_not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/docs/search?q=", agent), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        // The docs are a management read: a key of the project, even with every read scope, is refused.
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead, ApiScopes.StorageRead]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/docs", key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    // covers: AC-1
    [Fact]
    public async Task The_raw_initialize_answer_offers_tools_resources_and_prompts_without_subscriptions_or_change_notices()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Raw");
        using var response = await client.SendAsync(McpRaw.Post(token), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        var json = body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal))?["data: ".Length..] ?? body;
        using var answer = JsonDocument.Parse(json);
        // The SDK adds logging itself and leaves out a listChanged that is false; nothing subscribes and no list changes.
        Assert.Equal("""{"logging":{},"prompts":{},"resources":{"subscribe":false},"tools":{}}""",
            answer.RootElement.GetProperty("result").GetProperty("capabilities").GetRawText());
    }

    // covers: AC-2, AC-3, AC-4, AC-19, AC-20
    [Fact]
    public async Task Resources_and_prompts_follow_the_tokens_scopes_and_its_issuers_live_role()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await SetUpAsync(client, admin);

        // A token with only storage.read: no schema entry, the schema read refused, every other config section listed as omitted with its scope.
        var (_, narrow) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead], name: "Narrow");
        await using (var mcp = await host.McpAsync(narrow, Cancel))
        {
            var listed = (await mcp.ListResourcesAsync(cancellationToken: Cancel)).Select(r => r.Uri).ToList();
            Assert.DoesNotContain("orvano://databases", listed);
            Assert.Contains("orvano://docs/start/mcp", listed);
            var refused = await RefusedAsync(() => ReadAsync(mcp, "orvano://databases/default/schema"));
            Assert.Equal(McpErrorCode.InvalidRequest, refused.ErrorCode);
            Assert.StartsWith("auth.scope_required:", Said(refused), StringComparison.Ordinal);
            Assert.Matches(@"\(request req_[0-9a-z]{26}\)$", Said(refused));

            using var config = JsonDocument.Parse(await ReadAsync(mcp, "orvano://project/config"));
            Assert.True(config.RootElement.GetProperty("config").GetProperty("storage").GetProperty("buckets").TryGetProperty("photos", out _));
            var omitted = config.RootElement.GetProperty("omitted").EnumerateArray()
                .ToDictionary(o => o.GetProperty("section").GetString()!, o => o.TryGetProperty("scope", out var scope) ? scope.GetString() : null);
            Assert.Equal(new Dictionary<string, string?>
            {
                ["auth.sign_in_methods"] = "auth.read",
                ["auth.security"] = null,
                ["auth.oauth_providers"] = null,
                ["platforms"] = null,
                ["databases"] = "database.read",
                ["database"] = "database.read",
                ["realtime.rooms"] = "realtime.read",
                ["email.topics"] = "email.read",
                ["email.templates"] = "email.read",
                ["functions"] = "functions.read",
                ["secrets"] = "functions.read",
                ["webhooks"] = "webhooks.read",
            }, omitted);
            Assert.False(config.RootElement.GetProperty("config").TryGetProperty("auth", out _));

            // AC-19: the prompt names what the token lacks and still answers its steps.
            var text = TextOf(await PromptAsync(mcp, "design_schema", new() { ["idea"] = "Recipes." }));
            Assert.EndsWith("This token lacks database.read and database.write, which these steps need; ask a person to issue a token with them.", text,
                StringComparison.Ordinal);
            // A docs page needs no scope.
            Assert.StartsWith("# ", await ReadAsync(mcp, "orvano://docs/storage/s3"), StringComparison.Ordinal);
        }

        // The issuer's live role: a viewer issuer still reads, and once removed the token no longer reaches /mcp at all.
        var (member, second) = await host.JoinAsync(admin, "admin", Cancel);
        var (_, issued) = await client.IssueAgentTokenAsync(second, project, Cancel, scopes: AllScopes, name: "Second");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/members/{member}", admin, project, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await using (var demoted = await host.McpAsync(issued, Cancel))
        {
            Assert.Contains("\"notes\"", await ReadAsync(demoted, "orvano://databases/default/schema"), StringComparison.Ordinal);
            Assert.Contains("PLANTED", await ReadAsync(demoted, "orvano://project/config"), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/members/{member}", admin, project), Cancel)).StatusCode);
        using var gone = await client.SendAsync(McpRaw.Post(issued, """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"orvano://databases"}}"""), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
        Assert.Equal("agent_token.issuer_inactive", (await gone.Content.ReadFromJsonAsync<JsonElement>(Cancel)).GetProperty("code").GetString());

        // Only agent tokens reach /mcp: a key and a console session get the gate's refusal for a resource read too.
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead]);
        using var keyed = await client.SendAsync(McpRaw.Post(key, """{"jsonrpc":"2.0","id":3,"method":"prompts/list"}"""), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, keyed.StatusCode);
    }

    // covers: AC-6, AC-7, AC-18, AC-22, AC-24
    [Fact]
    public async Task A_bad_uri_or_prompt_argument_answers_its_json_rpc_error_logs_and_counts_it_without_the_value()
    {
        var calls = new ConcurrentQueue<string>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Orvano.Ai" && instrument.Name.StartsWith("orvano.ai.mcp.", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            calls.Enqueue($"{instrument.Name} {string.Join(" ", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))}"));
        meters.Start();

        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead, ApiScopes.LogsRead], name: "Errors");
        await using var mcp = await host.McpAsync(token, Cancel);

        foreach (var uri in new[] { "orvano://nowhere_marker", "orvano://docs/start%zz", "orvano://databases?x=secret_query_marker", "https://example.com/" })
        {
            var refused = await RefusedAsync(() => ReadAsync(mcp, uri));
            Assert.Equal(McpErrorCode.ResourceNotFound, refused.ErrorCode);
            Assert.Equal("Unknown resource. Call resources/list for the resources this server offers.", Said(refused));
        }

        var missing = await RefusedAsync(() => ReadAsync(mcp, "orvano://docs/start/nope"));
        Assert.Equal(McpErrorCode.ResourceNotFound, missing.ErrorCode);
        Assert.Equal("No docs page start/nope. Call search_docs to find one.", Said(missing));
        var odd = await RefusedAsync(() => ReadAsync(mcp, "orvano://docs/Start/Odd_marker"));
        Assert.Equal("No docs page that slug. Call search_docs to find one.", Said(odd));

        var unknown = await RefusedAsync(() => PromptAsync(mcp, "nope_prompt_marker"));
        Assert.Equal(McpErrorCode.InvalidParams, unknown.ErrorCode);
        Assert.DoesNotContain("nope_prompt_marker", Said(unknown), StringComparison.Ordinal);
        var badId = await RefusedAsync(() => PromptAsync(mcp, "debug_request", new() { ["request_id"] = "req_secret_value_marker" }));
        Assert.Equal(McpErrorCode.InvalidParams, badId.ErrorCode);
        Assert.Contains("request_id", Said(badId), StringComparison.Ordinal);
        Assert.DoesNotContain("secret_value_marker", Said(badId), StringComparison.Ordinal);
        var extra = await RefusedAsync(() => PromptAsync(mcp, "design_schema", new() { ["idea"] = "x", ["colour"] = "crimson_marker" }));
        Assert.DoesNotContain("crimson_marker", Said(extra), StringComparison.Ordinal);

        // A read that worked, for the ok lines.
        await ReadAsync(mcp, "orvano://events");
        TextOf(await PromptAsync(mcp, "debug_request", new() { ["request_id"] = RequestId }));

        Assert.Contains("orvano.ai.mcp.resource_reads resource=unknown outcome=refused", calls);
        Assert.Contains("orvano.ai.mcp.resource_reads resource=doc outcome=refused", calls);
        Assert.Contains("orvano.ai.mcp.resource_reads resource=events outcome=ok", calls);
        Assert.Contains("orvano.ai.mcp.prompt_gets prompt=unknown outcome=refused", calls);
        Assert.Contains("orvano.ai.mcp.prompt_gets prompt=debug_request outcome=refused", calls);
        Assert.Contains("orvano.ai.mcp.prompt_gets prompt=debug_request outcome=ok", calls);

        var lines = host.Logs.Entries.Where(e => e.Category.Contains("McpResourceReader", StringComparison.Ordinal) || e.Category.Contains("McpPromptRunner", StringComparison.Ordinal))
            .Select(e => e.Message).ToList();
        Assert.Contains(lines, l => l.StartsWith("MCP resource events answered ok", StringComparison.Ordinal) && l.Contains("req_", StringComparison.Ordinal));
        // AC-7: a refused URI makes no in process read.
        Assert.Contains(lines, l => l == "MCP resource unknown answered refused (code -32002, page , inner requests )");
        Assert.Contains(lines, l => l == "MCP prompt unknown answered refused (code -32602)");
        foreach (var marker in new[] { "nowhere_marker", "secret_query_marker", "Odd_marker", "nope_prompt_marker", "secret_value_marker", "crimson_marker", token })
        {
            Assert.DoesNotContain(marker, host.Logs.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain(calls, c => c.Contains(marker, StringComparison.Ordinal));
        }
    }

    // covers: AC-3, AC-7
    [Fact]
    public async Task A_list_of_databases_over_the_result_cap_says_so()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:Mcp:MaxResultBytes"] = "16384" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Lister");
        await using var mcp = await host.McpAsync(token, Cancel);
        Assert.Contains("\"default\"", await ReadAsync(mcp, "orvano://databases"), StringComparison.Ordinal);

        await TenancyTestHelpers.ExecuteAsync(owner, """
            INSERT INTO db_meta.databases (id, project_id, name, type, created_at, created_by_type)
            SELECT gen_random_uuid(), $1, 'a_database_with_a_long_name_' || g, 'postgres', now(), 'system' FROM generate_series(1, 99) g
            """, Cancel, ProjectId.Parse(project, null).Value);
        var refused = await RefusedAsync(() => ReadAsync(mcp, "orvano://databases"));
        Assert.Equal(McpErrorCode.InvalidRequest, refused.ErrorCode);
        Assert.Equal("The list of databases is too large for one resource read. Call list_databases to read it in pages.", Said(refused));
    }

    // covers: AC-21
    [Fact]
    public async Task Nothing_an_agent_reads_through_resources_prompts_or_the_docs_tools_holds_a_planted_secret()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await SetUpAsync(client, admin);

        const string SmtpPassword = "plant-smtp-password-0069";
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project,
            new { host = "127.0.0.1", port = 2525, security = "starttls", username = "agent", password = SmtpPassword, from_address = "app@example.com" }), Cancel),
            HttpStatusCode.OK, Cancel);
        const string GoogleSecret = "plant-google-client-secret-0069";
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/oauth_providers/google", admin, project,
            new { client_id = "plant.apps.googleusercontent.com", client_secret = GoogleSecret }), Cancel), HttpStatusCode.OK, Cancel);
        var hook = await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/path-secret-0069?token=query-secret-0069", ["*"]);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        var (_, other) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Other");
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: AllScopes, name: "Scanner");
        string[] planted = [FunctionSecret, hook.GetProperty("secret").GetString()!, SmtpPassword, GoogleSecret, key, other, token, "path-secret-0069", "query-secret-0069"];

        var answers = new StringBuilder();
        await using (var mcp = await host.McpAsync(token, Cancel))
        {
            foreach (var resource in await mcp.ListResourcesAsync(cancellationToken: Cancel))
            {
                answers.AppendLine(resource.Uri).AppendLine(resource.Description);
                answers.AppendLine(await ReadAsync(mcp, resource.Uri));
            }

            foreach (var framework in new[] { "next", "flutter", "typescript", "dart" })
            {
                answers.AppendLine(TextOf(await PromptAsync(mcp, "scaffold_app", new() { ["framework"] = framework })));
                answers.AppendLine(TextOf(await PromptAsync(mcp, "add_auth", new() { ["framework"] = framework })));
            }

            answers.AppendLine(TextOf(await PromptAsync(mcp, "add_auth")));
            answers.AppendLine(TextOf(await PromptAsync(mcp, "design_schema", new() { ["idea"] = "x" })));
            answers.AppendLine(TextOf(await PromptAsync(mcp, "debug_request", new() { ["request_id"] = RequestId })));

            foreach (var query in new[] { "secret", "webhook signing secret", "smtp password", "api key" })
            {
                var result = await mcp.CallToolAsync("search_docs", new Dictionary<string, object?> { ["q"] = query }, cancellationToken: Cancel);
                answers.AppendLine(result.Text());
            }
        }

        var text = answers.ToString();
        Assert.Contains("PLANTED", text, StringComparison.Ordinal);
        foreach (var secret in planted)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        foreach (var secret in planted)
        {
            Assert.DoesNotContain(secret, host.Logs.AllText, StringComparison.Ordinal);
        }
    }

    private const string FunctionSecret = "plant-function-secret-0069";

    /// <summary>A project with a table, a bucket, a function, a secret, a webhook and a template; answers the project.</summary>
    private static async Task<string> SetUpAsync(HttpClient client, TestSession admin)
    {
        var project = await client.CreateProjectIdAsync(admin, "Resources", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.CreateBucketAsync(admin, project, new { name = "photos" });
        await client.CreateFunctionAsync(admin, project);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "PLANTED", value = FunctionSecret }), Cancel),
            HttpStatusCode.OK, Cancel);
        await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/person", ["*"]);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates", admin, project,
            new { key = "welcome", name = "Welcome", subject = "Welcome", text = "Hi {{email}}" }), Cancel), HttpStatusCode.Created, Cancel);
        return project;
    }
}
