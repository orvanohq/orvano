using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0033: the refusals, the lookup limit, the touch, the reach of the agent mark and a password change ending the issuer's tokens.</summary>
public sealed class AgentTokenRefusalTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string GraceEmail = "grace@orvano.example.com";
    private const string GracePassword = "another horse battery staple";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-8
    [Fact]
    public async Task Sixty_unknown_agent_tokens_from_one_address_lock_out_its_slash_64_for_the_rest_of_the_minute_only()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 8, 12, 0, 10, TimeSpan.Zero));
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (revoked, revokedToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Revoked");
        var (_, good) = await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Good");
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{revoked.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);

        const string Peer = "2001:db8:5:6::10";
        for (var i = 0; i < 70; i++)
        {
            // A revoked token and a good one were found, so they never count.
            await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", revokedToken, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "agent_token.revoked");
        }

        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", good, peer: Peer), Cancel)).StatusCode);
            await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", "ora_" + new string('1', 48), peer: Peer), Cancel),
                HttpStatusCode.Unauthorized, "agent_token.invalid");
        }

        // A token this process accepted passes (spec 0101, AC-1). One it does not know, as after a restart, is locked out
        // with the rest, although it is good.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", good, peer: Peer), Cancel)).StatusCode);
        var limiter = host.Services.GetRequiredKeyedService<RejectionLimiter>(RejectionLimiter.AgentTokens);
        limiter.Forget(UserTestSupport.Sha256(good));
        using var limited = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", good, peer: "2001:db8:5:6::99"), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "agent_token.lookups_limited");
        Assert.Equal("50", limited.Headers.GetValues("Retry-After").Single());

        // A wrong form is answered as invalid and costs no lookup; another /64 is untouched; the next minute is free again.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", "ora_bad", peer: Peer), Cancel), HttpStatusCode.Unauthorized, "agent_token.invalid");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", good, peer: "2001:db8:5:7::1"), Cancel)).StatusCode);
        limiter.Forget(UserTestSupport.Sha256(good));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", good, peer: Peer), Cancel)).StatusCode);
    }

    // covers: AC-8
    [Fact]
    public async Task The_database_down_during_a_lookup_answers_service_unavailable_and_an_expired_token_says_when()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (issued, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, expiresInSeconds: 300);

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/read", token), Cancel),
            HttpStatusCode.Unauthorized, "agent_token.expired");
        Assert.Contains(issued.GetProperty("expires_at").GetDateTimeOffset().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            expired.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var app = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>().AppUser;
        await ExecuteAsync(owner, $"REVOKE EXECUTE ON FUNCTION ai.find_agent_token(bytea) FROM PUBLIC, \"{app}\"", Cancel);
        using var response = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel);
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.StartsWith("An agent token could not be checked", StringComparison.Ordinal));
    }

    // covers: AC-21
    [Fact]
    public async Task Last_used_is_written_at_most_every_interval_with_no_event_and_never_for_a_refused_token()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (issued, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read"]);
        var id = AgentTokenId.Parse(issued.GetProperty("id").GetString()!, null).Value;
        async Task<string> LastUsedAsync() =>
            (await ColumnAsync(owner, $"SELECT coalesce(to_char(last_used_at AT TIME ZONE 'UTC', 'HH24:MI:SS'), 'never') FROM ai.agent_tokens WHERE id = '{id}'", Cancel)).Single();

        Assert.Equal("never", await LastUsedAsync());
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        // A missing scope refuses the call, and the token was still used.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/read", token, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        var first = await LastUsedAsync();
        Assert.NotEqual("never", first);

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel)).StatusCode);
        Assert.Equal(first, await LastUsedAsync());

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel)).StatusCode);
        var third = await LastUsedAsync();
        Assert.NotEqual(first, third);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{issued.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(10));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel), HttpStatusCode.Unauthorized, "agent_token.revoked");
        Assert.Equal(third, await LastUsedAsync());
    }

    // covers: AC-6, AC-9, AC-10
    [Fact]
    public async Task An_agent_reaches_a_marked_operation_only_with_its_scope_and_no_unmarked_management_operation()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, authOnly) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["auth.read"]);
        var (_, everything) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"], name: "Everything");

        // A marked operation needs its scope; project.get needs none.
        var missing = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema", authOnly), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Contains("database.read", missing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/projects/{project}", authOnly), Cancel), HttpStatusCode.OK, Cancel);

        // Every unmarked management operation is closed, whatever the token holds.
        foreach (var (method, path) in new (HttpMethod, string)[]
        {
            (HttpMethod.Get, "/v1/agent_tokens"),
            (HttpMethod.Post, "/v1/agent_tokens"),
            (HttpMethod.Get, "/v1/members"),
            (HttpMethod.Get, "/v1/api_keys"),
            (HttpMethod.Get, "/v1/projects"),
            (HttpMethod.Get, "/v1/audit_events"),
            (HttpMethod.Get, "/v1/account/session"),
        })
        {
            var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(method, path, everything, json: method == HttpMethod.Post ? new { } : null), Cancel),
                HttpStatusCode.Forbidden, "auth.forbidden");
            Assert.Equal("An agent token may not call this endpoint. A person must do it in the console or the CLI.", refused.GetProperty("detail").GetString());
        }
    }

    // covers: AC-18
    [Fact]
    public async Task A_password_change_ends_the_issuer_s_tokens_and_no_one_else_s()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, grace) = await host.JoinAsync(admin, "developer", Cancel, GraceEmail);
        var (graces, graceToken) = await client.IssueAgentTokenAsync(grace, project, Cancel, name: "Grace's");
        var (_, adminToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Admin's");
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);

        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", grace, new { current_password = GracePassword, new_password = "a fresh horse battery staple" }), Cancel),
            HttpStatusCode.OK, Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(["issuer_password_changed"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens WHERE id = $1", Cancel,
            AgentTokenId.Parse(graces.GetProperty("id").GetString()!, null).Value));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", graceToken), Cancel), HttpStatusCode.Unauthorized, "agent_token.revoked");
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", adminToken), Cancel), HttpStatusCode.OK, Cancel);
    }
}
