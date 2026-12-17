// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063: who may read, approve and deny a sign in, and how (AC-10 to AC-13).</summary>
public sealed class AgentOAuthConsentTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Get = "/v1/agent_authorization";
    private const string Approve = "/v1/agent_authorization/approve";
    private const string Deny = "/v1/agent_authorization/deny";
    private static readonly object Grant = new { name = "Claude Code", scopes = new[] { "database.read" } };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-10, AC-13
    [Fact]
    public async Task Only_a_console_session_with_the_browsers_cookie_reaches_the_request()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, handle) = await client.PendingAsync(Cancel);

        // No cookie, a cookie of the wrong form, another browser: 404, and nothing looked up for the wrong form.
        foreach (var cookie in (string?[])[null, "short", handle[..42] + "!"])
        {
            using var response = await client.SendAsync(Consent(HttpMethod.Get, Get, admin, cookie), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.NotFound, "agent_authorization.not_found");
        }

        // A viewer reads and denies but may not approve.
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        using (var read = await client.SendAsync(Consent(HttpMethod.Get, Get, viewer, handle), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        using (var approve = await client.SendAsync(Consent(HttpMethod.Post, Approve, viewer, handle, project, Grant), Cancel))
        {
            await ApiTestHost.ProblemAsync(approve, HttpStatusCode.Forbidden, "auth.role_required");
        }

        // A CLI login, a key and an agent token get 403 from all three.
        var cli = await client.CliLoginAsync(admin, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel);
        foreach (var (method, path) in ((HttpMethod, string)[])[(HttpMethod.Get, Get), (HttpMethod.Post, Approve), (HttpMethod.Post, Deny)])
        {
            var body = method == HttpMethod.Get ? null : Grant;
            using (var asCli = WithCli(method, path, cli.Token, body, project))
            {
                asCli.Headers.Add("Cookie", $"{AuthCookie}={handle}");
                await ApiTestHost.ProblemAsync(await client.SendAsync(asCli, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            }

            using (var asKey = WithKey(method, path, key, project, body))
            {
                asKey.Headers.Add("Cookie", $"{AuthCookie}={handle}");
                await ApiTestHost.ProblemAsync(await client.SendAsync(asKey, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            }

            using (var asAgent = AsAgent(method, path, agent, project, body))
            {
                asAgent.Headers.Add("Cookie", $"{AuthCookie}={handle}");
                await ApiTestHost.ProblemAsync(await client.SendAsync(asAgent, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            }
        }

        Assert.Equal(["pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));

        // The CLI refusal on approve names the browser.
        using var cliApprove = WithCli(HttpMethod.Post, Approve, cli.Token, Grant, project);
        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(cliApprove, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal("Approve this in the console in your browser.", problem.GetProperty("detail").GetString());
    }

    // Spec 0097, SR-02: a later sign in in the same browser replaces the cookie; approve stays bound to what was read.
    [Fact]
    public async Task Approve_takes_only_the_request_the_page_read_even_after_the_browsers_cookie_changed()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, shown) = await client.PendingAsync(Cancel);
        string tag;
        using (var read = await client.SendAsync(Consent(HttpMethod.Get, Get, admin, shown), Cancel))
        {
            tag = (await JsonAsync(read, HttpStatusCode.OK, Cancel)).GetProperty("request_tag").GetString()!;
        }

        Assert.Equal(TagOf(host, shown), tag);
        Assert.DoesNotContain(shown, tag, StringComparison.Ordinal);

        // Another sign in starts in the same browser, so the cookie now names it; the page still holds the first tag.
        var (_, swapped) = await client.PendingAsync(Cancel);
        using (var approve = await client.SendAsync(Consent(HttpMethod.Post, Approve, admin, swapped, project,
            new { request_tag = tag, name = "Claude Code", scopes = new[] { "database.read" } }), Cancel))
        {
            await ApiTestHost.ProblemAsync(approve, HttpStatusCode.Conflict, "agent_authorization.changed");
        }

        // No tag at all is a validation failure; neither request was decided and no code exists.
        using (var untagged = await client.SendAsync(Consent(HttpMethod.Post, Approve, admin, swapped, project, Grant), Cancel))
        {
            var problem = await ApiTestHost.ProblemAsync(untagged, HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == "request_tag");
        }

        Assert.Equal(["pending", "pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_codes", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM core.outbox_events WHERE type LIKE 'agent_authorization.%'", Cancel));

        // The page reads the request again and approves what it now shows.
        Assert.StartsWith(RedirectUri, await client.ApproveAsync(admin, swapped, project, Cancel), StringComparison.Ordinal);
        Assert.Equal(["approved", "pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests ORDER BY status", Cancel));
    }

    // covers: AC-11
    [Fact]
    public async Task Approve_checks_the_grant_like_agent_token_create()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, handle) = await client.PendingAsync(Cancel);

        using var bad = await client.SendAsync(Consent(HttpMethod.Post, Approve, admin, handle, project,
            new { request_tag = TagOf(host, handle), name = "", scopes = new[] { "nope" }, expires_in_seconds = 10 }), Cancel);
        var problem = await ApiTestHost.ProblemAsync(bad, HttpStatusCode.BadRequest, "request.validation_failed");
        var fields = problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()).Order(StringComparer.Ordinal);
        Assert.Equal(["expires_in_seconds", "name", "scopes"], fields);
        Assert.Equal(["pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));
    }

    // covers: AC-11, AC-12, AC-13
    [Fact]
    public async Task Approve_and_deny_answer_decided_expired_and_the_token_limit()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:AgentTokens:MaxLivePerProject"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // Deny by anyone signed in; the redirect says access_denied with state and iss; the event has no project.
        var (_, denied) = await client.PendingAsync(Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        using (var deny = await client.SendAsync(Consent(HttpMethod.Post, Deny, viewer, denied), Cancel))
        {
            var body = await JsonAsync(deny, HttpStatusCode.OK, Cancel);
            Assert.Equal("denied", body.GetProperty("status").GetString());
            var answer = QueryOf(body.GetProperty("redirect_to").GetString()!);
            Assert.Equal("access_denied", answer["error"]);
            Assert.Equal("The person denied access.", answer["error_description"]);
            Assert.Equal("s-1", answer["state"]);
            Assert.Equal(OrvanoAppFactory.TestPublicUrl, answer["iss"]);
            Assert.Contains(deny.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AuthCookie + "=;", StringComparison.Ordinal));
        }

        // AC-12: the row records who denied and when; a viewer may deny.
        Assert.Equal(["denied true true"],
            await ColumnAsync(owner, "SELECT r.status || ' ' || (r.decided_by = a.id)::text || ' ' || (r.decided_at IS NOT NULL)::text FROM ai.oauth_requests r JOIN auth.accounts a ON a.email = 'grace@orvano.example.com' WHERE r.status <> 'pending'", Cancel));
        Assert.Equal(["agent_authorization.denied account -"],
            await ColumnAsync(owner, "SELECT action || ' ' || actor_type || ' ' || coalesce(project_id::text, '-') FROM core.audit_events WHERE action LIKE 'agent_authorization.%'", Cancel));
        using (var again = await client.SendAsync(Consent(HttpMethod.Post, Approve, admin, denied, project, Tagged(host, denied, Grant)), Cancel))
        {
            var problem = await ApiTestHost.ProblemAsync(again, HttpStatusCode.Conflict, "agent_authorization.decided");
            Assert.Contains("denied", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        using (var read = await client.SendAsync(Consent(HttpMethod.Get, Get, admin, denied), Cancel))
        {
            await ApiTestHost.ProblemAsync(read, HttpStatusCode.NotFound, "agent_authorization.not_found");
        }

        // Expired.
        var (_, expired) = await client.PendingAsync(Cancel);
        await ExecuteAsync(owner, "UPDATE ai.oauth_requests SET expires_at = now() - interval '1 second' WHERE status = 'pending'", Cancel);
        foreach (var path in (string[])[Approve, Deny])
        {
            using var response = await client.SendAsync(Consent(HttpMethod.Post, path, admin, expired, project, Tagged(host, expired, Grant)), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.NotFound, "agent_authorization.not_found");
        }

        // The project's token limit is checked at approve and nothing changes.
        await client.IssueAgentTokenAsync(admin, project, Cancel);
        var (_, full) = await client.PendingAsync(Cancel);
        using (var limited = await client.SendAsync(Consent(HttpMethod.Post, Approve, admin, full, project, Tagged(host, full, Grant)), Cancel))
        {
            await ApiTestHost.ProblemAsync(limited, HttpStatusCode.Conflict, "agent_token.limit_reached");
        }

        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_codes", Cancel));
        Assert.Contains("pending", await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));
    }

    // covers: AC-13
    [Fact]
    public async Task A_dry_run_writes_nothing_and_keeps_the_cookie_and_replays_follow_the_secret_rule()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, handle) = await client.PendingAsync(Cancel);

        foreach (var path in (string[])[Approve, Deny])
        {
            using var dry = Consent(HttpMethod.Post, path, admin, handle, project, Tagged(host, handle, Grant));
            dry.Headers.Add("Orvano-Dry-Run", "true");
            using var response = await client.SendAsync(dry, Cancel);
            var envelope = await JsonAsync(response, HttpStatusCode.OK, Cancel);
            Assert.True(envelope.GetProperty("dry_run").GetBoolean());
            Assert.Equal(JsonValueKind.Null, envelope.GetProperty("result").GetProperty("redirect_to").ValueKind);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(["pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_codes", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM core.outbox_events WHERE type LIKE 'agent_authorization.%'", Cancel));

        // An approve replay cannot show its code again; a deny replay replays.
        using (var first = Consent(HttpMethod.Post, Approve, admin, handle, project, Tagged(host, handle, Grant)))
        {
            first.Headers.Add("Idempotency-Key", "approve-1");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(first, Cancel)).StatusCode);
        }

        using (var replay = Consent(HttpMethod.Post, Approve, admin, handle, project, Tagged(host, handle, Grant)))
        {
            replay.Headers.Add("Idempotency-Key", "approve-1");
            await ApiTestHost.ProblemAsync(await client.SendAsync(replay, Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");
        }

        var (_, other) = await client.PendingAsync(Cancel);
        string? firstAnswer = null;
        for (var i = 0; i < 2; i++)
        {
            using var deny = Consent(HttpMethod.Post, Deny, admin, other);
            deny.Headers.Add("Idempotency-Key", "deny-1");
            using var response = await client.SendAsync(deny, Cancel);
            var text = (await JsonAsync(response, HttpStatusCode.OK, Cancel)).GetRawText();
            firstAnswer ??= text;
            Assert.Equal(firstAnswer, text);
        }
    }
}
