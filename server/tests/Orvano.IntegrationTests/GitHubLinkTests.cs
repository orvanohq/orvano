using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0066: the links API, deploy now, the callback route, the leak scan and the cleanup.</summary>
public sealed class GitHubLinkTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record Setup(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, GitHubStub Stub, FakeExecutor Executor,
        StubRepository Repository, string Project) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<Setup> StartAsync(IReadOnlyDictionary<string, string>? more = null, Func<HttpClient, TestSession, Task>? beforeApp = null)
    {
        var stub = github.Stub;
        stub.Reset();
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub, executor, more);
        var client = host.Client();
        if (beforeApp is not null)
        {
            await beforeApp(client, admin);
        }

        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        var repository = stub.AddRepository("acme/api", 9501, 55, "main", commit,
            GitHubStub.Archive("acme/api", commit, ("fn/index.js", "export default () => 'hi';"), ("fn/package.json", """{"name":"hello"}""")));
        var project = await client.CreateProjectIdAsync(admin, "Links", Cancel);
        await client.CreateFunctionAsync(admin, project);
        return new Setup(host, owner, admin, client, stub, executor, repository, project);
    }

    private static HttpRequestMessage Set(Setup s, object body, TestSession? session = null) => Fn(HttpMethod.Post, "/hello/github", session ?? s.Admin, s.Project, body);

    private static async Task<string> CodeAsync(HttpResponseMessage response, HttpStatusCode status) =>
        (await JsonAsync(response, status, Cancel)).GetProperty("code").GetString()!;

    private static Task<List<string>> LinkEventsAsync(Setup s) =>
        ColumnAsync(s.Owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'function_github_link.%' ORDER BY seq", Cancel);

    // covers: AC-8
    [Fact]
    public async Task A_link_checks_every_field_and_the_repository_and_writes_once_for_the_same_values()
    {
        await using var s = await StartAsync();
        foreach (var body in new object[]
        {
            new { repository = "acme", branch = "main" },
            new { repository = "-acme/api", branch = "main" },
            new { repository = "acme/..", branch = "main" },
            new { repository = "acme/api", branch = "" },
            new { repository = "acme/api", branch = "feature..x" },
            new { repository = "acme/api", branch = "-main" },
            new { repository = "acme/api", branch = "main.lock" },
            new { repository = "acme/api", branch = "a b" },
            new { repository = "acme/api", branch = "main", folder = "/fn" },
            new { repository = "acme/api", branch = "main", folder = "fn/" },
            new { repository = "acme/api", branch = "main", folder = "../fn" },
        })
        {
            Assert.Equal("request.validation_failed", await CodeAsync(await s.Client.SendAsync(Set(s, body), Cancel), HttpStatusCode.BadRequest));
        }

        Assert.Equal("github.repository_not_found",
            await CodeAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/missing", branch = "main" }), Cancel), HttpStatusCode.UnprocessableEntity));
        Assert.Equal("function_github_link.not_found",
            await CodeAsync(await s.Client.SendAsync(Fn(HttpMethod.Get, "/hello/github", s.Admin, s.Project), Cancel), HttpStatusCode.NotFound));

        var dry = Set(s, new { repository = "acme/api", branch = "main", folder = "fn" });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal("acme/api", (await JsonAsync(await s.Client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("result").GetProperty("repository").GetString());
        Assert.Empty(await LinkEventsAsync(s));

        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "Acme/API", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "dev", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["function_github_link.created", "function_github_link.updated"], await LinkEventsAsync(s));

        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.SendAsync(Fn(HttpMethod.Delete, "/hello/github", s.Admin, s.Project), Cancel)).StatusCode);
        Assert.Equal("function_github_link.not_found",
            await CodeAsync(await s.Client.SendAsync(Fn(HttpMethod.Delete, "/hello/github", s.Admin, s.Project), Cancel), HttpStatusCode.NotFound));
        Assert.Equal(["function_github_link.created", "function_github_link.updated", "function_github_link.deleted"], await LinkEventsAsync(s));
        Assert.Equal(3L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM core.audit_events WHERE action LIKE 'function_github_link.%'", Cancel));

        // Another project's function is not found.
        var other = await s.Client.CreateProjectIdAsync(s.Admin, "Other", Cancel);
        Assert.Equal("function.not_found",
            await CodeAsync(await s.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github", s.Admin, other, new { repository = "acme/api", branch = "main" }), Cancel),
                HttpStatusCode.NotFound));
    }

    // covers: AC-8, AC-14
    [Fact]
    public async Task A_viewer_and_an_agent_without_admin_may_not_change_what_runs()
    {
        await using var s = await StartAsync();
        var (_, viewer) = await s.Host.JoinAsync(s.Admin, "viewer", Cancel);
        Assert.Equal("auth.role_required",
            await CodeAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main" }, viewer), Cancel), HttpStatusCode.Forbidden));

        var (_, narrow) = await s.Client.IssueAgentTokenAsync(s.Admin, s.Project, Cancel, scopes: ["functions.write"]);
        Assert.Equal("agent.approval_required", await CodeAsync(await s.Client.SendAsync(
            AsAgent(HttpMethod.Post, "/v1/functions/hello/github", narrow, s.Project, new { repository = "acme/api", branch = "main" }), Cancel), HttpStatusCode.Forbidden));
        Assert.Equal("agent.approval_required", await CodeAsync(await s.Client.SendAsync(
            AsAgent(HttpMethod.Post, "/v1/functions/hello/github/deploy", narrow, s.Project), Cancel), HttpStatusCode.Forbidden));

        var (_, wide) = await s.Client.IssueAgentTokenAsync(s.Admin, s.Project, Cancel, scopes: ["functions.write", "admin"]);
        using (var linked = await s.Client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions/hello/github", wide, s.Project,
                   new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        }

        using (var read = await s.Client.SendAsync(AsAgent(HttpMethod.Get, "/v1/functions/hello/github", narrow, s.Project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        }

        using (var deployed = await s.Client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions/hello/github/deploy", wide, s.Project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, deployed.StatusCode);
        }

        // Delete has no agent mark at all.
        using var deleted = await s.Client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/functions/hello/github", wide, s.Project), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, deleted.StatusCode);
    }

    // covers: AC-8
    [Fact]
    public async Task Linking_again_after_a_rename_stores_the_new_name()
    {
        await using var s = await StartAsync();
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        s.Repository.FullName = "acme/renamed";

        var link = await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/renamed", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal("acme/renamed", link.GetProperty("repository").GetString());
        Assert.Equal(["function_github_link.created", "function_github_link.updated"], await LinkEventsAsync(s));
        await JsonAsync(await s.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github/deploy", s.Admin, s.Project), Cancel), HttpStatusCode.Created, Cancel);
    }

    // covers: AC-10
    [Fact]
    public async Task Deploy_now_builds_the_branch_head_and_refuses_a_missing_branch_or_a_moved_repository()
    {
        await using var s = await StartAsync();
        var deploy = () => Fn(HttpMethod.Post, "/hello/github/deploy", s.Admin, s.Project);
        Assert.Equal("function_github_link.not_found", await CodeAsync(await s.Client.SendAsync(deploy(), Cancel), HttpStatusCode.NotFound));
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);

        var dry = deploy();
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var planned = await JsonAsync(await s.Client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, planned.GetProperty("status").GetInt32());
        Assert.Equal(s.Repository.Branches["main"], planned.GetProperty("result").GetProperty("git").GetProperty("commit").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM functions.builds", Cancel));
        Assert.DoesNotContain(s.Stub.Calls, c => c.StartsWith("GET codeload/", StringComparison.Ordinal));

        var keyed = deploy();
        keyed.Headers.Add("Idempotency-Key", "deploy-now-1");
        var build = await JsonAsync(await s.Client.SendAsync(keyed, Cancel), HttpStatusCode.Created, Cancel);
        var again = deploy();
        again.Headers.Add("Idempotency-Key", "deploy-now-1");
        using (var replayed = await s.Client.SendAsync(again, Cancel))
        {
            Assert.Equal(build.GetProperty("id").GetString(), (await JsonAsync(replayed, HttpStatusCode.Created, Cancel)).GetProperty("id").GetString());
            Assert.True(replayed.Headers.Contains("Idempotency-Replayed"));
        }

        Assert.Equal(1L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM functions.builds WHERE source_format = 'github' AND deploy", Cancel));
        await s.Host.RunBuildsAsync();
        Assert.Single(s.Executor.Builds);

        s.Repository.Branches.Clear();
        Assert.Equal("github.branch_not_found", await CodeAsync(await s.Client.SendAsync(deploy(), Cancel), HttpStatusCode.UnprocessableEntity));

        // The name now belongs to another repository: the link's ID no longer matches.
        s.Stub.Repositories.TryRemove(9501, out _);
        s.Stub.AddRepository("acme/api", 9599, 55, "main", GitHubStub.NewCommit(), [1]);
        Assert.Equal("github.repository_not_found", await CodeAsync(await s.Client.SendAsync(deploy(), Cancel), HttpStatusCode.UnprocessableEntity));
    }

    // covers: AC-11
    [Fact]
    public async Task A_deleted_branch_is_gone_even_when_a_tag_has_its_name()
    {
        await using var s = await StartAsync();
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        s.Repository.Tags["main"] = s.Repository.Branches["main"];
        s.Repository.Branches.Clear();

        using var deploy = await s.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github/deploy", s.Admin, s.Project), Cancel);
        Assert.Equal("github.branch_not_found", await CodeAsync(deploy, HttpStatusCode.UnprocessableEntity));
        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM functions.builds", Cancel));
    }

    // covers: AC-3
    [Fact]
    public async Task The_callback_and_the_webhook_are_the_only_github_routes_and_stay_out_of_the_contract()
    {
        await using var s = await StartAsync();
        var routes = s.Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/github", StringComparison.Ordinal) == true)
            .Select(e => $"{string.Join(',', e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods)} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["GET /github/app/callback", "POST /github/webhook"], routes);

        var contract = await (await s.Client.GetAsync(new Uri("/v1/contract/openapi", UriKind.Relative), Cancel)).Content.ReadAsStringAsync(Cancel);
        using var document = JsonDocument.Parse(contract);
        Assert.DoesNotContain(document.RootElement.GetProperty("paths").EnumerateObject(), p => p.Name.StartsWith("/github/", StringComparison.Ordinal));
    }

    // covers: AC-17
    [Fact]
    public async Task The_trim_drops_old_deliveries_and_ended_flows_and_a_deleted_project_takes_its_links()
    {
        await using var s = await StartAsync(beforeApp: (client, admin) => StartManifestAsync(client, admin));
        await JsonAsync(await s.Client.SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel), HttpStatusCode.OK, Cancel);
        using (var ping = await s.Client.SendAsync(s.Stub.Delivery("ping", "{\"zen\":\"Keep it logically awesome.\"}"), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
        }

        await ExecuteAsync(s.Owner, "INSERT INTO github.deliveries (delivery_id, event, body_hash, received_at) VALUES (gen_random_uuid(), 'push', sha256('old'), now() - interval '8 days')", Cancel);
        await ExecuteAsync(s.Owner, "UPDATE github.manifest_flows SET expires_at = now() - interval '1 second'", Cancel);
        await ExecuteAsync(s.Owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'github.trim', '{}', 'queued', now() - interval '1 second', 0, now())", Cancel);
        await s.Host.RunBuildsAsync();
        Assert.Equal(1L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM github.deliveries", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM github.manifest_flows", Cancel));

        await s.Host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{s.Project}", s.Admin), Cancel)).StatusCode);
        await s.Host.Relay().RelayOnceAsync(Cancel);
        await s.Host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        await s.Host.RunBuildsAsync();
        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM functions.github_links", Cancel));
    }

    // covers: AC-18, AC-13
    [Fact]
    public async Task No_secret_of_the_app_or_github_reaches_a_log_event_audit_row_job_or_answer()
    {
        var state = "";
        var nonce = "";
        await using var s = await StartAsync(new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Information",
            ["Logging:LogLevel:Npgsql"] = "Information",
        }, async (client, admin) =>
        {
            (_, state, nonce) = await StartManifestAsync(client, admin);
        });
        var bodies = new StringBuilder();
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var response = await s.Client.SendAsync(request, Cancel);
            bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            return response;
        }

        using (await SendAsync(Callback(state, "code_leak", nonce)))
        {
        }

        await SendAsync(Set(s, new { repository = "acme/api", branch = "main", folder = "fn" }));
        await SendAsync(Fn(HttpMethod.Get, "/hello/github", s.Admin, s.Project));
        await SendAsync(Request(HttpMethod.Get, "/v1/github/app", s.Admin));
        await SendAsync(Request(HttpMethod.Get, "/v1/github/installations", s.Admin));
        await SendAsync(Request(HttpMethod.Get, "/v1/github/installations/55/repositories", s.Admin));
        await SendAsync(Request(HttpMethod.Get, "/v1/github/app/deliveries", s.Admin));
        await SendAsync(s.Stub.Delivery("push", GitHubStub.PushBody(s.Repository, "main", s.Repository.Branches["main"], ["fn/index.js"])));
        await SendAsync(s.Stub.Delivery("push", "{}", signature: "sha256=" + new string('1', 64)));
        await s.Host.RunBuildsAsync();
        await s.Host.RunBuildsAsync();
        s.Stub.Fault = GitHubStubFault.ArchiveGone;
        await SendAsync(Fn(HttpMethod.Post, "/hello/github/deploy", s.Admin, s.Project));
        s.Stub.Fault = GitHubStubFault.None;
        await s.Host.FlushLogsAsync();

        var rows = new StringBuilder();
        foreach (var sql in new[]
        {
            "SELECT coalesce(string_agg(payload::text, E'\\n'), '') FROM core.outbox_events",
            "SELECT coalesce(string_agg(coalesce(diff::text, '') || ' ' || coalesce(target_id, ''), E'\\n'), '') FROM core.audit_events",
            "SELECT coalesce(string_agg(payload::text, E'\\n'), '') FROM core.jobs",
            "SELECT coalesce(string_agg(message || ' ' || coalesce(fields::text, ''), E'\\n'), '') FROM logs.entries",
            "SELECT coalesce(string_agg(text, E'\\n'), '') FROM functions.build_logs",
            "SELECT coalesce(string_agg(slug || client_id, ''), '') FROM github.app",
        })
        {
            rows.AppendLine(await ScalarAsync<string>(s.Owner, sql, Cancel));
        }

        var needles = new List<(string Name, string Value)>
        {
            ("client secret", s.Stub.ClientSecret),
            ("webhook secret", s.Stub.WebhookSecret),
            ("private key", "PRIVATE KEY"),
            ("manifest state", state),
            ("flow nonce", nonce),
            ("manifest code", "code_leak"),
            ("codeload token", "codeload_"),
            ("jwt", "eyJ"),
        };
        needles.AddRange(s.Stub.IssuedTokens.Select(t => ("installation token", t)));
        Assert.NotEmpty(s.Stub.IssuedTokens);
        foreach (var (where, text) in new[] { ("logs", s.Host.Logs.AllText), ("answers", bodies.ToString()), ("rows", rows.ToString()) })
        {
            foreach (var (name, value) in needles)
            {
                Assert.False(text.Contains(value, StringComparison.Ordinal), $"The {name} reached the {where}.");
            }
        }
    }
}
