using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Outbound;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0066: the manifest flow, the App's status and removal, and the reachability checks.</summary>
public sealed class GitHubAppTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private GitHubStub Stub
    {
        get
        {
            github.Stub.Reset();
            return github.Stub;
        }
    }

    private static string ErrorOf(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        var marker = "github_error=";
        var at = location.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at > 0, $"Expected an error redirect, got {location}.");
        return location[(at + marker.Length)..];
    }

    // covers: AC-2, AC-3, AC-13
    [Fact]
    public async Task The_callback_stores_the_app_sealed_and_redirects_created()
    {
        var stub = Stub;
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();

        var (manifest, state, nonce) = await StartManifestAsync(client, admin, new { owner = "user", name = "My Orvano" });
        Assert.StartsWith($"{stub.BaseUrl}/settings/apps/new?state=", manifest.GetProperty("action_url").GetString(), StringComparison.Ordinal);
        using (var parsed = JsonDocument.Parse(manifest.GetProperty("manifest").GetString()!))
        {
            var root = parsed.RootElement;
            Assert.Equal("My Orvano", root.GetProperty("name").GetString());
            Assert.Equal("http://localhost:8080/github/webhook", root.GetProperty("hook_attributes").GetProperty("url").GetString());
            Assert.Equal("http://localhost:8080/github/app/callback", root.GetProperty("redirect_url").GetString());
            Assert.False(root.GetProperty("public").GetBoolean());
            Assert.Equal("read", root.GetProperty("default_permissions").GetProperty("contents").GetString());
            // Spec 0087 adds pull_requests write and the pull_request event for preview comments.
            Assert.Equal("write", root.GetProperty("default_permissions").GetProperty("pull_requests").GetString());
            Assert.Equal(["push", "pull_request"], root.GetProperty("default_events").EnumerateArray().Select(e => e.GetString()));
        }

        Assert.Empty(stub.Calls);
        stub.Code = "code_ok";
        using var finished = await client.SendAsync(Callback(state, stub.Code, nonce), Cancel);
        Assert.Equal(HttpStatusCode.SeeOther, finished.StatusCode);
        Assert.Equal("http://localhost:8080/console/settings/?github=created", finished.Headers.Location!.ToString());

        var stored = await ScalarAsync<string>(owner, "SELECT encode(private_key, 'escape') FROM github.app", Cancel);
        Assert.DoesNotContain("PRIVATE KEY", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(stub.WebhookSecret, await ScalarAsync<string>(owner, "SELECT encode(webhook_secret, 'escape') FROM github.app", Cancel), StringComparison.Ordinal);
        Assert.Equal(["github_app.created"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'github_app.%' ORDER BY seq", Cancel));
        Assert.Equal(["github_app.created"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'github_app.%'", Cancel));

        // The state is single use.
        using var again = await client.SendAsync(Callback(state, "code_ok", nonce), Cancel);
        Assert.Equal("state_invalid", ErrorOf(again));

        var status = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", admin), Cancel), HttpStatusCode.OK, Cancel);
        var app = status.GetProperty("app");
        Assert.Equal(stub.AppId, app.GetProperty("app_id").GetInt64());
        Assert.Equal("user", app.GetProperty("owner_type").GetString());
        Assert.Equal($"{stub.BaseUrl}/apps/{stub.Slug}/installations/new", app.GetProperty("install_url").GetString());
        Assert.Equal($"{stub.BaseUrl}/settings/apps/{stub.Slug}", app.GetProperty("settings_url").GetString());
        Assert.Equal("http://localhost:8080/github/webhook", status.GetProperty("webhook_url").GetString());

        var second = await client.SendAsync(Request(HttpMethod.Post, "/v1/github/app/manifest", admin, new { owner = "user" }), Cancel);
        Assert.Equal("github.app_exists", (await JsonAsync(second, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
    }

    // covers: AC-3
    [Fact]
    public async Task Each_bad_callback_redirects_with_its_reason_and_calls_no_github_before_the_state_checks()
    {
        var stub = Stub;
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();

        var (_, state, nonce) = await StartManifestAsync(client, admin);
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback(state, "code_x", null), Cancel)));
        (_, state, _) = await StartManifestAsync(client, admin);
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback(state, "code_x", nonce), Cancel)));
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback("not-a-state", "code_x", nonce), Cancel)));
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback(null, "code_x", nonce), Cancel)));

        (_, state, nonce) = await StartManifestAsync(client, admin);
        await ExecuteAsync(owner, "UPDATE github.manifest_flows SET expires_at = now() - interval '1 minute'", Cancel);
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback(state, "code_x", nonce), Cancel)));

        // A demoted admin's flow does not finish.
        (_, state, nonce) = await StartManifestAsync(client, admin);
        await ExecuteAsync(owner, "UPDATE projects.members SET role = 'developer'", Cancel);
        Assert.Equal("state_invalid", ErrorOf(await client.SendAsync(Callback(state, "code_x", nonce), Cancel)));
        await ExecuteAsync(owner, "UPDATE projects.members SET role = 'admin'", Cancel);
        Assert.Empty(stub.Calls);

        // An exchange GitHub refuses, and an answer that does not check out.
        (_, state, nonce) = await StartManifestAsync(client, admin);
        stub.Code = "code_good";
        Assert.Equal("exchange_failed", ErrorOf(await client.SendAsync(Callback(state, "code_other", nonce), Cancel)));
        (_, state, nonce) = await StartManifestAsync(client, admin);
        stub.KeyBits = 1024;
        Assert.Equal("exchange_failed", ErrorOf(await client.SendAsync(Callback(state, "code_good", nonce), Cancel)));
        stub.KeyBits = 2048;

        // An organization flow answered for another owner.
        (_, state, nonce) = await StartManifestAsync(client, admin, new { owner = "organization", organization = "acme" });
        stub.Code = "code_org";
        stub.OwnerType = "Organization";
        stub.OwnerLogin = "evil";
        Assert.Equal("exchange_failed", ErrorOf(await client.SendAsync(Callback(state, "code_org", nonce), Cancel)));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM github.app", Cancel));

        // An App already set up.
        stub.OwnerType = "User";
        stub.OwnerLogin = "octo";
        (_, state, nonce) = await StartManifestAsync(client, admin);
        var (_, late, lateNonce) = await StartManifestAsync(client, admin);
        stub.Code = "code_first";
        using (var made = await client.SendAsync(Callback(state, "code_first", nonce), Cancel))
        {
            Assert.EndsWith("?github=created", made.Headers.Location!.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal("app_exists", ErrorOf(await client.SendAsync(Callback(late, "code_first", lateNonce), Cancel)));
    }

    // covers: AC-2
    [Fact]
    public async Task The_start_checks_its_fields_and_an_organization_flow_posts_to_the_organization()
    {
        var stub = Stub;
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();

        foreach (var body in new object[]
        {
            new { owner = "team" },
            new { owner = "organization" },
            new { owner = "organization", organization = "-bad-" },
            new { owner = "user", organization = "acme" },
            new { owner = "user", name = new string('n', 35) },
        })
        {
            var refused = await client.SendAsync(Request(HttpMethod.Post, "/v1/github/app/manifest", admin, body), Cancel);
            Assert.Equal("request.validation_failed", (await JsonAsync(refused, HttpStatusCode.BadRequest, Cancel)).GetProperty("code").GetString());
        }

        var (manifest, _, _) = await StartManifestAsync(client, admin, new { owner = "organization", organization = "acme" });
        Assert.StartsWith($"{stub.BaseUrl}/organizations/acme/settings/apps/new?state=", manifest.GetProperty("action_url").GetString(), StringComparison.Ordinal);

        var dry = Request(HttpMethod.Post, "/v1/github/app/manifest", admin, new { owner = "user" });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        using var dryAnswer = await client.SendAsync(dry, Cancel);
        Assert.Equal(HttpStatusCode.OK, dryAnswer.StatusCode);
        Assert.False(dryAnswer.Headers.Contains("Set-Cookie"));
    }

    // covers: AC-4, AC-13
    [Fact]
    public async Task Removing_the_app_keeps_the_links_and_a_new_app_serves_them()
    {
        var stub = Stub;
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();
        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        stub.AddRepository("acme/api", 9101, 77, "main", commit, GitHubStub.Archive("acme/api", commit, ("index.js", "hi")));
        var project = await client.CreateProjectIdAsync(admin, "Removal", Cancel);
        await client.CreateFunctionAsync(admin, project);
        using (var linked = await client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/github", admin, project, new { repository = "acme/api", branch = "main" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        }

        using (var removed = await client.SendAsync(Request(HttpMethod.Delete, "/v1/github/app", admin), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        var status = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("app").ValueKind);
        Assert.Equal(["github_app.created", "github_app.deleted"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'github_app.%' ORDER BY seq", Cancel));
        using (var again = await client.SendAsync(Request(HttpMethod.Delete, "/v1/github/app", admin), Cancel))
        {
            Assert.Equal("github.app_not_configured", (await JsonAsync(again, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
        }

        // With no App, a delivery is refused and a link set too; the link itself stays.
        var push = GitHubStub.PushBody(stub.Repositories[9101], "main", commit, ["index.js"]);
        using (var refused = await client.SendAsync(stub.Delivery("push", push), Cancel))
        {
            Assert.Equal("github.app_not_configured", (await JsonAsync(refused, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
        }

        var link = await JsonAsync(await client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/github", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("acme/api", link.GetProperty("repository").GetString());

        await CreateAppAsync(client, admin, stub);
        using var accepted = await client.SendAsync(stub.Delivery("push", push), Cancel);
        Assert.Equal(1, (await JsonAsync(accepted, HttpStatusCode.Accepted, Cancel)).GetProperty("queued").GetInt32());
    }

    // covers: AC-5
    [Fact]
    public async Task Installations_and_their_repositories_are_listed_from_github()
    {
        var stub = Stub;
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();

        using (var none = await client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations", admin), Cancel))
        {
            Assert.Equal("github.app_not_configured", (await JsonAsync(none, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
        }

        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        stub.AddRepository("octo/one", 9201, 501, "main", commit, GitHubStub.Archive("octo/one", commit, ("index.js", "1")));
        stub.AddRepository("octo/two", 9202, 501, "main", commit, GitHubStub.Archive("octo/two", commit, ("index.js", "2")));

        var installations = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations", admin), Cancel), HttpStatusCode.OK, Cancel);
        var installation = Assert.Single(installations.GetProperty("data").EnumerateArray());
        Assert.Equal(501, installation.GetProperty("id").GetInt64());
        Assert.Equal("octo", installation.GetProperty("account").GetString());

        var repositories = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations/501/repositories", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["octo/one", "octo/two"], repositories.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("full_name").GetString()).Order(StringComparer.Ordinal));
        Assert.All(stub.Tokens, t => Assert.True(t.Revoked));
        Assert.All(stub.Tokens, t => Assert.Contains("\"metadata\":\"read\"", t.Permissions, StringComparison.Ordinal));

        using var missing = await client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations/999/repositories", admin), Cancel);
        Assert.Equal("github.installation_not_found", (await JsonAsync(missing, HttpStatusCode.NotFound, Cancel)).GetProperty("code").GetString());
    }

    // covers: AC-5
    [Fact]
    public async Task The_next_page_keeps_the_size_of_the_page_its_cursor_came_from()
    {
        var stub = Stub;
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();
        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        for (var i = 1; i <= 5; i++)
        {
            stub.AddRepository($"octo/r{i}", 9300 + i, 510, "main", commit, []);
            stub.Installations[510 + i] = $"octo{i}";
        }

        async Task<(long[] Ids, string? Cursor)> PageAsync(string path, string query)
        {
            var page = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"{path}?{query}", admin), Cancel), HttpStatusCode.OK, Cancel);
            return ([.. page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetInt64())], page.GetProperty("next_cursor").GetString());
        }

        var repositories = "/v1/github/installations/510/repositories";
        var (first, cursor) = await PageAsync(repositories, "limit=2");
        Assert.Equal([9301L, 9302L], first);
        var (second, next) = await PageAsync(repositories, $"limit=50&cursor={cursor}");
        Assert.Equal([9303L, 9304L], second);
        var (third, end) = await PageAsync(repositories, $"limit=1&cursor={next}");
        Assert.Equal([9305L], third);
        Assert.Null(end);

        (first, cursor) = await PageAsync("/v1/github/installations", "limit=4");
        Assert.Equal([510L, 511L, 512L, 513L], first);
        (second, end) = await PageAsync("/v1/github/installations", $"limit=1&cursor={cursor}");
        Assert.Equal([514L, 515L], second);
        Assert.Null(end);

        // A cursor made before it held the size names only the page, and the page's size is the request's.
        static string Rewrite(string cursor, string keys)
        {
            var json = JsonNode.Parse(WebEncoders.Base64UrlDecode(cursor))!;
            json["k"] = JsonNode.Parse(keys);
            return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json.ToJsonString()));
        }

        (second, _) = await PageAsync(repositories, $"limit=2&cursor={Rewrite(next!, "[2]")}");
        Assert.Equal([9303L, 9304L], second);
        foreach (var keys in new[] { "[2,0]", "[2,101]", "[2,\"2\"]", "[2,1.5]", "[1,2]", "[2,2,2]", "[]" })
        {
            using var refused = await client.SendAsync(Request(HttpMethod.Get, $"{repositories}?cursor={Rewrite(next!, keys)}", admin), Cancel);
            Assert.Equal("pagination.cursor_invalid", (await JsonAsync(refused, HttpStatusCode.BadRequest, Cancel)).GetProperty("code").GetString());
        }
    }

    // covers: AC-3
    [Fact]
    public async Task A_callback_the_database_ends_says_to_start_again_since_its_state_is_spent()
    {
        var stub = Stub;
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();
        var (_, state, nonce) = await StartManifestAsync(client, admin);
        stub.Code = "code_db";

        await ExecuteAsync(owner, "ALTER TABLE github.app RENAME TO app_away", Cancel);
        using var failed = await client.SendAsync(Callback(state, "code_db", nonce), Cancel);
        await ExecuteAsync(owner, "ALTER TABLE github.app_away RENAME TO app", Cancel);

        var problem = await JsonAsync(failed, HttpStatusCode.ServiceUnavailable, Cancel);
        Assert.Equal("service.unavailable", problem.GetProperty("code").GetString());
        Assert.Contains("Start again in the console", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Contains("delete", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Try again", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // The same link again cannot finish: the state was taken.
        using var again = await client.SendAsync(Callback(state, "code_db", nonce), Cancel);
        Assert.Equal("state_invalid", ErrorOf(again));
    }

    // covers: AC-12
    [Fact]
    public async Task Deliveries_with_only_failures_are_not_reachable()
    {
        var stub = Stub;
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();
        await CreateAppAsync(client, admin, stub);

        var empty = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app/deliveries", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("reachable").ValueKind);

        var now = DateTimeOffset.UtcNow;
        stub.HookDeliveries.Enqueue(new { delivered_at = now.AddMinutes(1).ToString("O"), @event = "push", status_code = 502, status = "Bad gateway" });
        stub.HookDeliveries.Enqueue(new { delivered_at = now.AddMinutes(2).ToString("O"), @event = "ping", status_code = 0, status = "Timed out" });
        stub.HookDeliveries.Enqueue(new { delivered_at = now.AddDays(-30).ToString("O"), @event = "push", status_code = 200, status = "OK" });
        var failing = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app/deliveries", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(failing.GetProperty("reachable").GetBoolean());
        Assert.Equal(2, failing.GetProperty("data").GetArrayLength());

        stub.HookDeliveries.Enqueue(new { delivered_at = now.AddMinutes(3).ToString("O"), @event = "push", status_code = 202, status = "Accepted" });
        var working = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app/deliveries", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(working.GetProperty("reachable").GetBoolean());
    }

    // covers: AC-12
    [Theory]
    [InlineData("http://localhost:8080", "unreachable")]
    [InlineData("https://10.0.0.5", "unreachable")]
    [InlineData("https://orvano.internal", "unreachable")]
    public async Task A_public_url_github_cannot_reach_refuses_the_start(string publicUrl, string result)
    {
        var stub = Stub;
        var settings = GitHubStub.Settings(stub);
        settings["GitHub:AllowLocal"] = "false";
        settings["GitHub:ApiUrl"] = "https://api.github.com";
        settings["GitHub:WebUrl"] = "https://github.com";
        settings["GitHub:CodeloadHost"] = "codeload.github.com";
        settings["Api:PublicUrl"] = publicUrl;
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, settings);
        await using var _h = host;
        using var client = host.Client();

        var status = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(result, status.GetProperty("public_url_check").GetProperty("result").GetString());
        var refused = await client.SendAsync(Request(HttpMethod.Post, "/v1/github/app/manifest", admin, new { owner = "user" }), Cancel);
        Assert.Equal("github.public_url_unreachable", (await JsonAsync(refused, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
    }

    // covers: AC-11
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.169.254")]
    public async Task Without_allow_local_a_github_call_to_a_private_address_is_refused_by_the_guard(string address)
    {
        // GitHub's API host resolves to a private address: the guard refuses the connect, so the conversion fails and
        // nothing reaches the stub, which listens on 127.0.0.1.
        var stub = Stub;
        stub.Code = "code" + Guid.NewGuid().ToString("N");
        var settings = new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = "https://orvano.example.com",
            ["GitHub:AllowLocal"] = "false",
            ["GitHub:ApiUrl"] = $"https://api.github.test:{new Uri(stub.BaseUrl).Port}",
            ["GitHub:WebUrl"] = "https://github.test",
            ["GitHub:CodeloadHost"] = "codeload.github.test",
        };
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, settings,
            services => services.Replace(ServiceDescriptor.Singleton<IOutboundDns>(new FixedDns(IPAddress.Parse(address)))));
        await using var _h = host;
        using var client = host.Client();

        var (_, state, nonce) = await StartManifestAsync(client, admin);
        using var response = await client.SendAsync(Callback(state, stub.Code, nonce), Cancel);

        Assert.Equal("exchange_failed", ErrorOf(response));
        Assert.Empty(stub.Calls);
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains("refused by the outbound guard", StringComparison.Ordinal));
        var status = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("app").ValueKind);
    }

    private sealed class FixedDns(IPAddress answer) : IOutboundDns
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(new[] { answer });
    }

    // covers: AC-16
    [Fact]
    public async Task The_console_may_post_its_forms_to_the_configured_github_only()
    {
        var stub = Stub;
        var (host, _, _) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();

        using var page = await client.GetAsync("/console/settings/", Cancel);
        Assert.Equal($"frame-ancestors 'none'; form-action 'self' {new Uri(stub.BaseUrl).GetLeftPart(UriPartial.Authority)}",
            string.Join(", ", page.Headers.GetValues("Content-Security-Policy")));
    }

    // covers: AC-4
    [Fact]
    public async Task A_developer_reads_the_status_but_may_not_start_or_remove()
    {
        var stub = Stub;
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub);
        await using var _h = host;
        using var client = host.Client();
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);

        using (var read = await client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", developer), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        foreach (var request in new[] { Request(HttpMethod.Post, "/v1/github/app/manifest", developer, new { owner = "user" }), Request(HttpMethod.Delete, "/v1/github/app", developer) })
        {
            var refused = await client.SendAsync(request, Cancel);
            Assert.Equal("auth.role_required", (await JsonAsync(refused, HttpStatusCode.Forbidden, Cancel)).GetProperty("code").GetString());
        }
    }
}
