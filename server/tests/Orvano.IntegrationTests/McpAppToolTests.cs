// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The auth, email and webhook tools of spec 0067 (AC-4 to AC-8), through the real MCP client and over HTTP.</summary>
public sealed class McpAppToolTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) => args.ToDictionary(a => a.Name, a => a.Value);

    // covers: AC-4, AC-5
    [Fact]
    public async Task An_agent_lists_and_creates_test_users_reads_sign_in_methods_and_changes_them_only_with_admin()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Auth", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        await using var mcp = await host.McpAsync(token, Cancel);

        var dry = await mcp.CallToolAsync("create_test_user", Args(("email", "tester@example.com"), ("dry_run", true)), cancellationToken: Cancel);
        Assert.False(dry.IsError, dry.Text());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        // Spec 0097, SR-25: labels are rule principals, so giving one needs the admin scope.
        var labelled = await mcp.CallToolAsync("create_test_user", Args(("email", "tester@example.com"), ("labels", new[] { "test" })), cancellationToken: Cancel);
        Assert.True(labelled.IsError);
        Assert.Contains("agent.approval_required", labelled.Text(), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        var made = await mcp.CallToolAsync("create_test_user", Args(("email", "tester@example.com")), cancellationToken: Cancel);
        Assert.False(made.IsError, made.Text());
        Assert.Equal("tester@example.com", made.Structured().GetProperty("email").GetString());
        Assert.False(made.Structured().GetProperty("has_password").GetBoolean());

        var listed = await mcp.CallToolAsync("list_users", Args(("search", "tester@")), cancellationToken: Cancel);
        Assert.False(listed.IsError, listed.Text());
        Assert.Equal("tester@example.com", Assert.Single(listed.Structured().GetProperty("data").EnumerateArray()).GetProperty("email").GetString());

        var config = await mcp.CallToolAsync("get_auth_config", cancellationToken: Cancel);
        Assert.False(config.IsError, config.Text());
        Assert.True(config.Structured().GetProperty("sign_up").GetBoolean());

        // Without admin, any switch is refused before anything is written, also as a dry run; an empty body changes nothing.
        foreach (var dryRun in new[] { true, false })
        {
            var refused = await mcp.CallToolAsync("configure_auth", Args(("sign_up", false), ("dry_run", dryRun)), cancellationToken: Cancel);
            Assert.True(refused.IsError);
            Assert.Contains("agent.approval_required", refused.Text(), StringComparison.Ordinal);
        }

        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/auth/sign_in_methods", token, json: new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'sign_in_methods.updated'", Cancel));

        var (_, trusted) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.AuthRead, ApiScopes.AuthWrite, "admin"]);
        var changed = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/auth/sign_in_methods", trusted, json: new { sign_up = false }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.False(changed.GetProperty("sign_up").GetBoolean());
        Assert.Equal(["agent"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'sign_in_methods.updated'", Cancel));

        // A token without auth.read sees neither tool and is refused them.
        var (_, narrow) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead]);
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/auth/sign_in_methods", narrow), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/users", narrow), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
    }

    // covers: AC-6, AC-7
    [Fact]
    public async Task An_agent_creates_a_template_and_its_test_goes_to_its_issuer_who_stays_hidden()
    {
        using var refusing = new RefusingSmtpServer();
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Templates:AgentTestsPerHour"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel, "Bakery");
        var email = $"{Guid.NewGuid():N}@example.com";
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email);
        var (_, token) = await client.IssueAgentTokenAsync(developer, project.Id, Cancel, scopes: [ApiScopes.EmailRead, ApiScopes.EmailWrite]);
        await using var mcp = await host.McpAsync(token, Cancel);

        var created = await mcp.CallToolAsync("create_email_template", Args(("key", "welcome"), ("name", "Welcome"), ("subject", "Welcome to {{app_name}}"),
            ("text", "Hi {{email}}, your code is {{code}}.")), cancellationToken: Cancel);
        Assert.False(created.IsError, created.Text());
        var listed = await mcp.CallToolAsync("list_email_templates", cancellationToken: Cancel);
        Assert.Equal("welcome", Assert.Single(listed.Structured().GetProperty("data").EnumerateArray()).GetProperty("key").GetString());

        // A planted SMTP refusal names the address; the agent's answer never does.
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port = refusing.Port, security = "none", from_address = "auth@orvano.example.com" }, Cancel);
        var failed = await mcp.CallToolAsync("send_test_email", Args(("key", "welcome")), cancellationToken: Cancel);
        Assert.True(failed.IsError);
        Assert.Contains("email.send_failed", failed.Text(), StringComparison.Ordinal);
        var local = email[..email.IndexOf('@', StringComparison.Ordinal)];
        Assert.DoesNotContain(local, failed.Text(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(local, failed.Structured().GetRawText(), StringComparison.OrdinalIgnoreCase);

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        for (var i = 0; i < 4; i++)
        {
            var dry = await mcp.CallToolAsync("send_test_email", Args(("key", "welcome"), ("dry_run", true)), cancellationToken: Cancel);
            Assert.False(dry.IsError, dry.Text());
            Assert.Equal(JsonValueKind.Null, dry.Structured().GetProperty("result").GetProperty("to").ValueKind);
        }

        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(email, Cancel));

        var sent = await mcp.CallToolAsync("send_test_email", Args(("key", "welcome"), ("variables", new { code = "1234" })), cancellationToken: Cancel);
        Assert.False(sent.IsError, sent.Text());
        Assert.Equal(JsonValueKind.Null, sent.Structured().GetProperty("to").ValueKind);
        Assert.DoesNotContain(local, sent.Text(), StringComparison.OrdinalIgnoreCase);
        var message = await mailpit.Mailpit.Client.SingleToAsync(email, Cancel);
        Assert.Equal("Welcome to Bakery", message.GetProperty("Subject").GetString());

        // The token's hourly cap of three counts every real try, the failed one too, and no dry run; a person's own test has none.
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/email/templates/welcome/test", token, project.Id, new { }), Cancel), HttpStatusCode.OK, Cancel);
        var capped = await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/email/templates/welcome/test", token, project.Id, new { }), Cancel);
        await ProblemAsync(capped, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        var mine = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/welcome/test", developer, project.Id, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(email, mine.GetProperty("to").GetString());
    }

    // covers: AC-7
    [Fact]
    public async Task A_test_send_needs_email_write_and_a_saved_template()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project.Id, Cancel, scopes: [ApiScopes.EmailWrite]);
        var (_, narrow) = await client.IssueAgentTokenAsync(admin, project.Id, Cancel, scopes: [ApiScopes.EmailRead]);
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/email/templates/welcome/test", narrow, project.Id, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.scope_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/email/templates/nothing/test", token, project.Id, new { }), Cancel),
            HttpStatusCode.NotFound, "email.template_not_found");
    }

    // covers: AC-8
    [Fact]
    public async Task An_admin_agent_creates_a_webhook_over_mcp_and_never_reads_its_secret()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var (_, plain) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite]);
        await using (var refusedMcp = await host.McpAsync(plain, Cancel))
        {
            var refused = await refusedMcp.CallToolAsync("create_webhook", Args(("url", "https://hooks.example.com/a"), ("events", new[] { "*" })), cancellationToken: Cancel);
            Assert.True(refused.IsError);
            Assert.Contains("agent.approval_required", refused.Text(), StringComparison.Ordinal);
        }

        var (_, trusted) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite, "admin"]);
        await using var mcp = await host.McpAsync(trusted, Cancel);
        var dry = await mcp.CallToolAsync("create_webhook", Args(("url", "https://hooks.example.com/a"), ("events", new[] { "*" }), ("dry_run", true)), cancellationToken: Cancel);
        Assert.False(dry.IsError, dry.Text());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));

        var made = await mcp.CallToolAsync("create_webhook", Args(("url", "https://hooks.example.com/a"), ("events", new[] { "*" })), cancellationToken: Cancel);
        Assert.False(made.IsError, made.Text());
        Assert.Equal(JsonValueKind.Null, made.Structured().GetProperty("secret").ValueKind);
        Assert.DoesNotContain("whsec_", made.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("whsec_", made.Structured().GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));

        // A person's create still answers the secret once.
        var person = await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/b", ["*"]);
        Assert.StartsWith("whsec_", person.GetProperty("secret").GetString(), StringComparison.Ordinal);
    }
}
