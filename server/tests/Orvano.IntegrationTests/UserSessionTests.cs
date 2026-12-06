using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Users, session starts and session ends through the API (spec 0016, AC-1, AC-2, AC-4, AC-8, AC-11, AC-12).</summary>
public sealed class UserSessionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_key_creates_a_user_starts_a_session_and_the_access_token_runs_as_that_user_until_sign_out()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);

        // AC-1: the user, its row, its event and its audit row (which never holds the email).
        var create = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "  Ada@Example.COM " }), Cancel);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var user = await AuthTestSupport.JsonAsync(create, HttpStatusCode.Created, Cancel);
        var userId = user.GetProperty("id").GetString()!;
        Assert.StartsWith("usr_", userId, StringComparison.Ordinal);
        Assert.Equal($"/v1/users/{userId}", create.Headers.Location?.OriginalString);
        Assert.Equal("Ada@Example.COM", user.GetProperty("email").GetString());
        Assert.Equal(project, user.GetProperty("project_id").GetString());
        Assert.Equal(0, user.GetProperty("labels").GetArrayLength());
        Assert.Equal("ada@example.com", await ScalarAsync<string>(owner, "SELECT email_normalized FROM auth.users WHERE core.typeid('usr', id) = $1", Cancel, userId));
        Assert.Equal([userId], await ColumnAsync(owner, "SELECT payload->>'user_id' FROM core.outbox_events WHERE type = 'user.created'", Cancel));
        Assert.Equal(["true"], await ColumnAsync(owner, "SELECT diff->'after'->>'has_email' FROM core.audit_events WHERE action = 'user.created'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE diff::text ILIKE '%ada@example%'", Cancel));

        var read = await AuthTestSupport.JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{userId}", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(userId, read.GetProperty("id").GetString());

        // AC-2: the session and its two tokens; the row holds only the refresh token's hash.
        var start = await client.SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{userId}/sessions", key, project, new { ip = "203.0.113.7", user_agent = "Probe/1.0" }), Cancel);
        Assert.Equal("/v1/auth/session", start.Headers.Location?.OriginalString);
        var tokens = await AuthTestSupport.JsonAsync(start, HttpStatusCode.Created, Cancel);
        var access = tokens.GetProperty("access_token").GetString()!;
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        var session = tokens.GetProperty("session");
        var sessionId = session.GetProperty("id").GetString()!;
        Assert.Matches(RefreshPattern, refresh);
        Assert.Equal("Bearer", tokens.GetProperty("token_type").GetString());
        Assert.Equal(900, tokens.GetProperty("expires_in").GetInt64());
        Assert.StartsWith("uss_", sessionId, StringComparison.Ordinal);
        Assert.Equal("server", session.GetProperty("sign_in_method").GetString());
        Assert.Equal("203.0.113.7", session.GetProperty("ip").GetString());
        Assert.Equal("Probe/1.0", session.GetProperty("user_agent").GetString());
        Assert.Equal(userId, tokens.GetProperty("user").GetProperty("id").GetString());
        var createdAt = session.GetProperty("created_at").GetDateTimeOffset();
        Assert.Equal(createdAt.AddDays(365), session.GetProperty("expires_at").GetDateTimeOffset());
        Assert.Equal(createdAt.AddDays(30), session.GetProperty("idle_expires_at").GetDateTimeOffset());
        Assert.Equal(Sha256(refresh), await ScalarAsync<byte[]>(owner, "SELECT refresh_token_hash FROM auth.user_sessions WHERE core.typeid('uss', id) = $1", Cancel, sessionId));
        Assert.Equal([sessionId], await ColumnAsync(owner, "SELECT payload->>'session_id' FROM core.outbox_events WHERE type = 'user_session.created'", Cancel));
        Assert.Equal(["server"], await ColumnAsync(owner, "SELECT diff->'after'->>'sign_in_method' FROM core.audit_events WHERE action = 'user_session.created'", Cancel));

        // AC-4: the access token runs as the user, in the project's organization, with no scopes.
        var who = await AuthTestSupport.JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/users/whoami", access, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("User", who.GetProperty("actor_type").GetString());
        Assert.Equal(JsonValueKind.Null, who.GetProperty("actor_name").ValueKind);
        Assert.Equal(project, who.GetProperty("project_id").GetString());
        Assert.False(who.GetProperty("has_scopes").GetBoolean());
        var actorId = who.GetProperty("actor_id").GetGuid();
        Assert.Equal(Wire.Ids.UserId.Parse(userId, null).Value, actorId);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Post, "/v1/test/users/write", access, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'probe.noted' AND actor_type = 'user' AND actor_id = $1", Cancel, actorId));

        var current = await AuthTestSupport.JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", access, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(sessionId, current.GetProperty("session").GetProperty("id").GetString());
        Assert.Equal(userId, current.GetProperty("user").GetProperty("id").GetString());

        // AC-8: a refresh swaps the refresh token and keeps expires_at; no event and no audit row.
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        var refreshed = await AuthTestSupport.JsonAsync(await client.SendAsync(Refresh(project, refresh), Cancel), HttpStatusCode.OK, Cancel);
        var newRefresh = refreshed.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refresh, newRefresh);
        Assert.Matches(RefreshPattern, newRefresh);
        Assert.Equal(session.GetProperty("expires_at").GetDateTimeOffset(), refreshed.GetProperty("session").GetProperty("expires_at").GetDateTimeOffset());
        Assert.Equal(Sha256(newRefresh), await ScalarAsync<byte[]>(owner, "SELECT refresh_token_hash FROM auth.user_sessions WHERE core.typeid('uss', id) = $1", Cancel, sessionId));
        Assert.Equal(Sha256(refresh), await ScalarAsync<byte[]>(owner, "SELECT previous_token_hash FROM auth.user_sessions WHERE core.typeid('uss', id) = $1", Cancel, sessionId));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        var newAccess = refreshed.GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", newAccess, project), Cancel)).StatusCode);

        // AC-11: sign out ends the session at once, for both tokens.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", newAccess, project), Cancel)).StatusCode);
        Assert.Equal(["signed_out"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'user_session.ended'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", newAccess, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, newRefresh), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
    }

    [Fact]
    public async Task An_email_is_unique_per_project_and_a_bad_email_is_refused_on_its_field()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, otherKey) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");

        await client.CreateUserAsync(key, project, Cancel, "grace@example.com");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "GRACE@example.com" }), Cancel), HttpStatusCode.Conflict, "user.email_taken");
        await client.CreateUserAsync(otherKey, other, Cancel, "grace@example.com");
        var none = await client.CreateUserAsync(key, project, Cancel);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("email").ValueKind);

        var bad = await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "not an email" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("email", bad.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_of_another_project_is_not_found_and_a_bad_ip_is_refused()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, otherKey) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var theirs = await client.CreateUserIdAsync(otherKey, other, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{theirs}", key, project), Cancel), HttpStatusCode.NotFound, "user.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{theirs}/sessions", key, project, new { }), Cancel), HttpStatusCode.NotFound, "user.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{theirs}/sessions", key, project), Cancel), HttpStatusCode.NotFound, "user.not_found");

        var mine = await client.CreateUserIdAsync(key, project, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{mine}/sessions", key, project, new { ip = "300.1.1.1" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var longAgent = await client.StartSessionAsync(key, project, mine, Cancel, new { user_agent = new string('a', 600) });
        Assert.Equal(512, longAgent.GetProperty("session").GetProperty("user_agent").GetString()!.Length);
    }

    [Fact]
    public async Task Sign_out_everywhere_ends_every_session_of_the_user_in_this_project_only_and_zero_sessions_writes_nothing()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, otherKey) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");

        var user = await client.CreateUserIdAsync(key, project, Cancel);
        var first = (await client.StartSessionAsync(key, project, user, Cancel)).GetProperty("access_token").GetString()!;
        var second = (await client.StartSessionAsync(key, project, user, Cancel)).GetProperty("access_token").GetString()!;
        var elsewhere = await client.SignedInUserAsync(otherKey, other, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/sessions", first, project), Cancel)).StatusCode);
        Assert.Equal(["signed_out_everywhere", "signed_out_everywhere"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'user_session.ended'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user_session.ended' AND diff->'after'->>'reason' = 'signed_out_everywhere'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", second, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", elsewhere.AccessToken, other), Cancel)).StatusCode);

        // The server end, with nothing left to end, answers 204 and writes nothing.
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{user}/sessions", key, project), Cancel)).StatusCode);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task A_server_end_ends_every_session_with_ended_by_server()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var signedIn = await client.SignedInUserAsync(key, project, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{signedIn.UserId}/sessions", key, project), Cancel)).StatusCode);
        Assert.Equal(["ended_by_server"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'user_session.ended'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", signedIn.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, signedIn.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
    }

    [Fact]
    public async Task A_start_past_the_cap_evicts_the_session_refreshed_longest_ago_and_parallel_starts_never_exceed_it()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Auth:UserSessions:MaxPerUser"] = "3" }, clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel);

        var sessions = new List<(string Id, string Refresh)>();
        for (var i = 0; i < 3; i++)
        {
            var body = await client.StartSessionAsync(key, project, user, Cancel);
            sessions.Add((body.GetProperty("session").GetProperty("id").GetString()!, body.GetProperty("refresh_token").GetString()!));
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        // The first session refreshes, so the second is now the one refreshed longest ago.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Refresh(project, sessions[0].Refresh), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(1));
        await client.StartSessionAsync(key, project, user, Cancel);

        Assert.Equal([sessions[1].Id], await ColumnAsync(owner, "SELECT payload->>'session_id' FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'evicted'", Cancel));
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.StartSessionAsync(key, project, user, Cancel)));
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }
}
