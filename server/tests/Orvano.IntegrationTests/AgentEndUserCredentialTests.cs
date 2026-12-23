// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// An agent never gets a credential for an end user, nor sets one (spec 0097, SR-01). An agent token with
/// <c>auth.write</c> reaches the <c>server</c> user operations by scope (spec 0033), but a session's tokens are a secret
/// shown once, which no answer to an agent carries (spec 0067), and a password or email it set would let it act as that
/// person after its own token ends. Keys keep every one of these operations.
/// </summary>
public sealed class AgentEndUserCredentialTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_agent_never_starts_a_session_for_an_end_user()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel, "ada@orvano.example.com");
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write"]);

        var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/users/{user}/sessions", agent, project, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.DoesNotContain("access_token", refused.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(["0"], await ColumnAsync(owner, "SELECT count(*)::text FROM auth.user_sessions", Cancel));

        // A dry run is refused the same way, before the handler.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/users/{user}/sessions", agent, project, new { }, dryRun: true), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");

        // A server key keeps the custom sign in.
        await client.StartSessionAsync(key, project, user, Cancel);
    }

    [Fact]
    public async Task An_agent_never_sets_an_end_users_password_or_email()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel, "ada@orvano.example.com");
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write"]);

        foreach (var body in new object[]
        {
            new { password = "correct horse battery staple" },
            new { email = "agent@orvano.example.com" },
            new { email_verified = true },
            new { labels = new[] { "test" }, password = "correct horse battery staple" },
        })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, body), Cancel),
                HttpStatusCode.Forbidden, "auth.forbidden");
        }

        Assert.Equal(["ada@orvano.example.com|f|f"], await ColumnAsync(owner,
            "SELECT email || '|' || (password_hash IS NOT NULL)::text::char || '|' || (email_verified_at IS NOT NULL)::text::char FROM auth.users", Cancel));

        // Blocking stays open to an agent (spec 0067, AC-4), and a key still sets a password.
        var blocked = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, new { blocked = true }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(blocked.GetProperty("blocked").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { password = "correct horse battery staple" }, Cancel)).StatusCode);
    }

    // Spec 0097, SR-25: a label is a principal in table and bucket rules, so an agent without admin that gave one to a
    // user whose email it chose would hand a person rule privileges its own scopes never held. It may still remove one.
    [Fact]
    public async Task An_agent_without_admin_never_gives_a_user_a_label_but_may_remove_one()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel, "ada@orvano.example.com");
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { labels = new[] { "beta", "test" } }, Cancel)).StatusCode);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write"]);

        // Creating a user with a label, adding one, and swapping one for another are refused, dry runs too.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/users", agent, project,
            new { email = "mallory@orvano.example.com", labels = new[] { "staff" } }), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/users", agent, project,
            new { email = "mallory@orvano.example.com", labels = new[] { "staff" } }, dryRun: true), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        foreach (var labels in new[] { new[] { "beta", "test", "staff" }, new[] { "staff" }, new[] { "beta", "staff" } })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, new { labels }), Cancel),
                HttpStatusCode.Forbidden, "agent.approval_required");
        }

        Assert.Equal(["ada@orvano.example.com|beta,test"], await ColumnAsync(owner,
            "SELECT string_agg(email || '|' || array_to_string(labels, ','), ';') FROM auth.users", Cancel));

        // Removing a label, keeping the same ones, and a user with no labels are allowed.
        var narrowed = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, new { labels = new[] { "test" } }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["test"], narrowed.GetProperty("labels").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, new { labels = new[] { "test" } }), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/users", agent, project,
            new { email = "tester@orvano.example.com", labels = Array.Empty<string>() }), Cancel)).StatusCode);

        // An agent with admin bypasses rules already, so it may give labels; so does a key.
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write", "admin"], name: "Admin agent");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", adminAgent, project, new { labels = new[] { "staff" } }), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { labels = new[] { "staff", "vip" } }, Cancel)).StatusCode);
    }

    // covers: spec 0101 AC-17
    [Fact]
    public async Task An_agent_without_admin_creates_no_user_while_sign_ups_are_closed()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write"]);
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write", "admin"], name: "Admin agent");
        await JsonAsync(await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/auth/sign_in_methods", admin, project, new { sign_up = false }), Cancel), HttpStatusCode.OK, Cancel);

        foreach (var dryRun in new[] { false, true })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/users", agent, project,
                new { email = "mallory@orvano.example.com" }, dryRun: dryRun), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        }

        Assert.Equal([], await ColumnAsync(owner, "SELECT email FROM auth.users", Cancel));

        // A key and an agent with admin still may.
        await client.CreateUserIdAsync(key, project, Cancel, "ada@orvano.example.com");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/users", adminAgent, project,
            new { email = "grace@orvano.example.com" }), Cancel)).StatusCode);
    }

    // The guard reads whether a field was sent, so an explicit null (removing a password or an email) is refused too.
    [Fact]
    public async Task An_agent_never_removes_an_end_users_password_or_email()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel, "ada@orvano.example.com");
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { password = "correct horse battery staple" }, Cancel)).StatusCode);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read", "auth.write"]);

        foreach (var body in new[] { "{\"password\": null}", "{\"email\": null, \"password\": null}", "{\"email_verified\": null}" })
        {
            using var request = AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, null);
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        Assert.Equal(["ada@orvano.example.com|t"], await ColumnAsync(owner,
            "SELECT email || '|' || (password_hash IS NOT NULL)::text::char FROM auth.users", Cancel));
    }
}
