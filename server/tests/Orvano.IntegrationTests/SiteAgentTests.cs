// Request bodies and tool arguments are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Text;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0090, AC-15 to AC-17 and AC-19: an agent lists, creates, deploys, promotes and rolls back sites through <c>/mcp</c>, never reads or sets an env value, and asks a person to delete a site.</summary>
public sealed class SiteAgentTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Decision = "SELECT status || ':' || coalesce(void_reason, '') FROM ai.approvals WHERE core.typeid('apr', id) = $1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] SiteScopes = [ApiScopes.SitesRead, ApiScopes.SitesWrite];

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) => args.ToDictionary(a => a.Name, a => a.Value);

    private static object File(string path, string content, string? encoding = null) =>
        encoding is null ? new { path, content } : new { path, content, encoding };

    private static async Task<CallToolResult> CallAsync(McpClient mcp, string tool, Dictionary<string, object?> arguments) =>
        await mcp.CallToolAsync(tool, arguments, cancellationToken: Cancel);

    private static System.Text.Json.JsonElement Ok(CallToolResult result)
    {
        Assert.False(result.IsError, result.Text());
        return result.Structured();
    }

    private static string CodeOf(CallToolResult result)
    {
        Assert.True(result.IsError, result.Text());
        return result.Structured().GetProperty("code").GetString()!;
    }

    // covers: AC-15, AC-16, AC-19 (spec 0090)
    [Fact]
    public async Task An_agent_creates_a_site_deploys_files_promotes_and_rolls_back_and_sees_env_names_only()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project, "blog", new { name = "blog", env_production = Env(("API_URL", "https://api.example.com"), ("TOKEN", "s3cret")) });
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);
        await using var mcp = await host.McpAsync(agent, Cancel);

        // AC-19: names only, for every Site the agent reads.
        var seen = Ok(await CallAsync(mcp, "get_site", Args(("site", "blog"))));
        Assert.True(seen.GetProperty("env_withheld").GetBoolean());
        Assert.Equal(["API_URL=", "TOKEN="], seen.GetProperty("env_production").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}"));
        var listed = Ok(await CallAsync(mcp, "list_sites", []));
        Assert.Equal("", listed.GetProperty("data")[0].GetProperty("env_production").GetProperty("TOKEN").GetString());
        var person = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, "/blog", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(person.GetProperty("env_withheld").GetBoolean());
        Assert.Equal("s3cret", person.GetProperty("env_production").GetProperty("TOKEN").GetString());

        // An agent never sets a value, a dry run included; a site without env is fine.
        Assert.Equal("site.env_people_only", CodeOf(await CallAsync(mcp, "create_site", Args(("name", "notes"), ("env_preview", Env(("A", "b")))))));
        Assert.Equal("site.env_people_only", CodeOf(await CallAsync(mcp, "create_site", Args(("name", "notes"), ("env_production", Env(("A", "b"))), ("dry_run", true)))));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.sites", Cancel));
        var notes = Ok(await CallAsync(mcp, "create_site", Args(("name", "notes"), ("env_production", new Dictionary<string, string>()))));
        Assert.True(notes.GetProperty("env_withheld").GetBoolean());

        // AC-16: a dry run deploy stores nothing.
        var v1Files = new[] { File("dist/index.html", "<html>v1</html>"), File("dist/app.js", Convert.ToBase64String(Encoding.UTF8.GetBytes("console.log(1);")), "base64") };
        var dry = Ok(await CallAsync(mcp, "deploy_site", Args(("site", "blog"), ("files", v1Files), ("dry_run", true))));
        Assert.Equal(2, dry.GetProperty("result").GetProperty("file_count").GetInt32());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Empty(host.SiteFilesOnDisk());

        // Deployed and promoted at once; the top folder is stripped as in an archive.
        var v1 = Ok(await CallAsync(mcp, "deploy_site", Args(("site", "blog"), ("files", v1Files), ("fallback", "index.html"), ("promote", true))));
        Assert.True(v1.GetProperty("production").GetBoolean());
        Assert.Equal((HttpStatusCode.OK, "<html>v1</html>"), await client.SiteTextAsync("blog", "/deep/link"));
        Assert.Equal((HttpStatusCode.OK, "console.log(1);"), await client.SiteTextAsync("blog", "/app.js"));

        var v2 = Ok(await CallAsync(mcp, "deploy_site", Args(("site", "blog"), ("files", new[] { File("index.html", "<html>v2</html>") }))));
        var v2Id = v2.GetProperty("id").GetString()!;
        Assert.False(v2.GetProperty("production").GetBoolean());
        var status = Ok(await CallAsync(mcp, "get_deployment_status", Args(("site", "blog"), ("deployment", v2Id))));
        Assert.Equal("ready", status.GetProperty("status").GetString());
        Assert.Equal(2, Ok(await CallAsync(mcp, "list_site_deployments", Args(("site", "blog")))).GetProperty("data").GetArrayLength());

        var promoted = Ok(await CallAsync(mcp, "promote_site_deployment", Args(("site", "blog"), ("deployment", v2Id))));
        Assert.Equal(v2Id, promoted.GetProperty("production_deployment_id").GetString());
        Assert.True(promoted.GetProperty("env_withheld").GetBoolean());
        Assert.Equal("", promoted.GetProperty("env_production").GetProperty("TOKEN").GetString());
        Assert.Equal((HttpStatusCode.OK, "<html>v2</html>"), await client.SiteTextAsync("blog"));
        var back = Ok(await CallAsync(mcp, "rollback_site", Args(("site", "blog"))));
        Assert.Equal(v1.GetProperty("id").GetString(), back.GetProperty("production_deployment_id").GetString());
        Assert.Equal("", back.GetProperty("env_production").GetProperty("TOKEN").GetString());

        // Each audit row names its tool; no event, audit row or answer to the agent holds the value.
        Assert.Equal(["site.created create_site", "site.promoted deploy_site", "site_deployment.created deploy_site", "site_deployment.created deploy_site",
                "site.promoted promote_site_deployment", "site.rolled_back rollback_site"],
            await ColumnAsync(owner, "SELECT action || ' ' || mcp_tool FROM core.audit_events WHERE action LIKE 'site%' AND mcp_tool IS NOT NULL ORDER BY occurred_at, action COLLATE \"C\"", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner,
            "SELECT (SELECT count(*) FROM core.outbox_events WHERE payload::text LIKE '%s3cret%') + (SELECT count(*) FROM core.audit_events WHERE diff::text LIKE '%s3cret%')", Cancel));
    }

    // covers: AC-16 (spec 0090)
    [Fact]
    public async Task A_deploy_from_files_refuses_bad_paths_duplicates_bad_base64_and_a_body_over_the_cap_and_stores_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Sites:Uploads:MaxInlineMb"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);

        async Task<string> RefusedAsync(object body, HttpStatusCode status, string code)
        {
            var problem = await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/sites/blog/deploy", agent, json: body), Cancel), status, code);
            return problem.GetProperty("detail").GetString()!;
        }

        Assert.Contains("files[1].path", await RefusedAsync(new { files = new[] { File("index.html", "a"), File("../x", "b") } },
            HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid"), StringComparison.Ordinal);
        Assert.Contains("files[0].content is not valid base64", await RefusedAsync(new { files = new[] { File("index.html", "%%%", "base64") } },
            HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid"), StringComparison.Ordinal);
        Assert.Contains("the same path twice", await RefusedAsync(new { files = new[] { File("index.html", "a"), File("index.html", "b") } },
            HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid"), StringComparison.Ordinal);
        await RefusedAsync(new { files = Array.Empty<object>() }, HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid");
        await RefusedAsync(new { files = new[] { File("index.html", new string('x', 1_200_000)) } }, HttpStatusCode.RequestEntityTooLarge,
            "site_deployment.archive_too_large");
        await RefusedAsync(new { files = new[] { File("index.html", "a") }, fallback = "missing.html" }, HttpStatusCode.UnprocessableEntity,
            "site_deployment.fallback_not_found");

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Empty(host.SiteFilesOnDisk());

        // Through /mcp the whole call is capped by Ai:Mcp:MaxRequestBytes first.
        await using var mcp = await host.McpAsync(agent, Cancel);
        var big = await Assert.ThrowsAnyAsync<HttpRequestException>(() => CallAsync(mcp, "deploy_site", Args(("site", "blog"), ("files", new[] { File("index.html", new string('x', 1_100_000)) }))));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Contains("request.too_large", big.Message, StringComparison.Ordinal);
    }

    // covers: AC-15, AC-16 (spec 0090)
    [Fact]
    public async Task An_agent_without_admin_cannot_deploy_promote_or_roll_back_a_nextjs_site_and_one_with_admin_can()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var made = await client.DeployAsync(admin, project, NextSource(), "shop");
        var deployment = made.GetProperty("id").GetString()!;
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.SitesRead], name: "Reader");
        var (_, root) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [.. SiteScopes, "admin"], name: "Admin");
        await using var mcp = await host.McpAsync(writer, Cancel);
        var source = new[] { File("app/package.json", """{"name":"shop","dependencies":{"next":"16.0.0"}}"""), File("app/app/page.js", "export default () => null;") };

        Assert.Equal("agent.approval_required", CodeOf(await CallAsync(mcp, "deploy_site", Args(("site", "shop"), ("files", source)))));
        Assert.Equal("agent.approval_required", CodeOf(await CallAsync(mcp, "promote_site_deployment", Args(("site", "shop"), ("deployment", deployment)))));
        Assert.Equal("agent.approval_required", CodeOf(await CallAsync(mcp, "rollback_site", Args(("site", "shop")))));
        var upload = AsAgent(HttpMethod.Post, "/v1/sites/shop/deployments", writer);
        upload.Content = ArchiveForm(NextSource());
        await ProblemAsync(await client.SendAsync(upload, Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/sites/shop/deploy", reader, json: new { files = source }), Cancel),
            HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.deployments", Cancel));

        await using var rootMcp = await host.McpAsync(root, Cancel);
        Assert.Equal("request.validation_failed", CodeOf(await CallAsync(rootMcp, "deploy_site", Args(("site", "shop"), ("files", source), ("fallback", "index.html")))));
        var queued = Ok(await CallAsync(rootMcp, "deploy_site", Args(("site", "shop"), ("files", source), ("promote", true))));
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.True(queued.GetProperty("promote_on_ready").GetBoolean());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'sites.run_build'", Cancel));
    }

    // covers: AC-15 (spec 0090)
    [Fact]
    public async Task Site_changes_kept_with_people_refuse_an_agent()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/sites/blog", agent, json: new { env_production = Env(("A", "b")) }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/sites/blog", agent), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/domains", agent, json: new { domain = "shop.example.test" }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "/blog/request_delete", admin, project, new { }), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    // covers: AC-17 (spec 0090)
    [Fact]
    public async Task An_agents_site_delete_waits_a_change_voids_it_and_a_persons_approval_deletes_it_with_its_domains_detached()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var first = (await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true")).GetProperty("id").GetString()!;
        var second = (await client.DeployAsync(admin, project, SpaArchive("v2"))).GetProperty("id").GetString()!;
        await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" });
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);
        await using var mcp = await host.McpAsync(agent, Cancel);

        var dry = Ok(await CallAsync(mcp, "delete_site", Args(("site", "blog"), ("dry_run", true))));
        Assert.Equal("pending", dry.GetProperty("result").GetProperty("pending_approval").GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        // A promote between the request and the decision voids it.
        var promoted = Ok(await CallAsync(mcp, "delete_site", Args(("site", "blog"), ("reason", "Moved to the new shop."))))
            .GetProperty("pending_approval").GetProperty("id").GetString()!;
        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{promoted}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("site_delete", seen.GetProperty("kind").GetString());
        Assert.Equal("Delete site blog", seen.GetProperty("title").GetString());
        var lines = seen.GetProperty("preview").GetProperty("lines").EnumerateArray().Select(l => l.GetString()).ToList();
        Assert.StartsWith("Delete site blog (sit_", lines[0], StringComparison.Ordinal);
        Assert.Equal("Its 2 deployments and their files are removed for good, and its name is free for any project.", lines[1]);
        Assert.Equal(["It is live: http://blog.sites.test.localhost will answer 404.", "1 custom domain is detached."],
            seen.GetProperty("preview").GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        await client.PromoteAsync(admin, project, second);
        var stale = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{promoted}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("target_changed", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A domain pointed away voids it too.
        var moved = Ok(await CallAsync(mcp, "delete_site", Args(("site", "blog")))).GetProperty("pending_approval").GetProperty("id").GetString()!;
        Assert.NotEqual(promoted, moved);
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Patch, "/shop.example.test", admin, project, new { target = (object?)null }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{moved}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal("voided:target_changed", await ScalarAsync<string>(owner, Decision, Cancel, moved));
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Patch, "/shop.example.test", admin, project, new { target = new { site = "blog" } }), Cancel),
            HttpStatusCode.OK, Cancel);

        // The person approves: the site goes, as that person, with its domain detached and the approval named.
        var approval = Ok(await CallAsync(mcp, "delete_site", Args(("site", "blog")))).GetProperty("pending_approval").GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.sites", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.domains WHERE site_id IS NULL", Cancel));
        Assert.Equal($"account|{approval}|2", await ScalarAsync<string>(owner,
            "SELECT actor_type || '|' || (payload->>'approval_id') || '|' || (payload->>'deployments_deleted') FROM core.outbox_events WHERE type = 'site.deleted'", Cancel));
        Assert.Equal($"{admin.AccountId}|{approval}", await ScalarAsync<string>(owner,
            "SELECT core.typeid('acc', actor_id::uuid) || '|' || (diff->'before'->>'approval_id') FROM core.audit_events WHERE action = 'site.deleted'", Cancel));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync(PreviewLabel(first))).Status);
    }

    // covers: AC-17, AC-22 (spec 0090)
    [Fact]
    public async Task A_site_a_person_deleted_first_answers_404_stays_pending_and_its_own_delete_settles_the_request()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: SiteScopes);
        await host.Consumers().RunConsumerOnceAsync("ai_approvals", Cancel);
        await using var mcp = await host.McpAsync(agent, Cancel);

        // An empty file deploys inline, as a static site's .nojekyll does.
        Ok(await CallAsync(mcp, "deploy_site", Args(("site", "blog"), ("files", new[] { File("index.html", "<html></html>"), File(".nojekyll", "") }))));

        var gone = Ok(await CallAsync(mcp, "delete_site", Args(("site", "blog")))).GetProperty("pending_approval").GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Sites(HttpMethod.Delete, "/blog", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{gone}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.NotFound, "site.not_found");
        Assert.Equal("pending:", await ScalarAsync<string>(owner, Decision, Cancel, gone));

        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_approvals", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal("voided:target_missing", await ScalarAsync<string>(owner, Decision, Cancel, gone));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'site.deleted' AND payload->>'approval_id' IS NULL", Cancel));
    }
}
