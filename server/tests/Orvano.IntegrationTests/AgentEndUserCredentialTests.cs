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
    public async Task An_agent_never_sets_an_end_users_password_or_email_but_may_set_labels()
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

        // Labels stay open to an agent (spec 0067, AC-4), and a key still sets a password.
        var labelled = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/users/{user}", agent, project, new { labels = new[] { "test" } }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["test"], labelled.GetProperty("labels").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { password = "correct horse battery staple" }, Cancel)).StatusCode);
    }
}
