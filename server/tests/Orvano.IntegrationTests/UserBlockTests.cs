using System.Net;
using System.Text.Json;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Blocking a user and the session list on both surfaces (spec 0027, AC-7, AC-9).</summary>
public sealed class UserBlockTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet meadow candle 77";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<long> CountAsync(string owner, string sql) => ScalarAsync<long>(owner, sql, Cancel);

    // covers: AC-7
    [Fact]
    public async Task A_block_ends_every_session_and_refuses_each_sign_in_without_spending_its_token_until_unblocked()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var signedUp = UserOf(await client.SignUpAsync(project, email, Cancel));
        var other = UserOf(await client.SignInWithPasswordAsync(project, email, Cancel));

        // A magic link and a reset link asked for before the block stay usable after the unblock.
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, email), Cancel)).StatusCode);
        var magic = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel)).StatusCode);
        var reset = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2));

        var blocked = await JsonAsync(await client.UpdateUserAsync(key, project, signedUp.UserId, new { blocked = true }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(blocked.GetProperty("blocked").GetBoolean());
        Assert.Equal(JsonValueKind.String, blocked.GetProperty("blocked_at").ValueKind);
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        Assert.Equal(2L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'blocked'"));

        // Tokens die at once.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", other.AccessToken, project), Cancel),
            HttpStatusCode.Unauthorized, "auth.session_ended");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, signedUp.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");

        // A wrong password is still a wrong password; the right one meets the block.
        var failuresBefore = await CountAsync(owner, "SELECT coalesce(sum(failures), 0)::bigint FROM auth.user_sign_in_failures");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = "wrong horse battery 9" }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.Forbidden, "auth.user_blocked");
        Assert.True(await CountAsync(owner, "SELECT coalesce(sum(failures), 0)::bigint FROM auth.user_sign_in_failures") <= failuresBefore);

        // Each start refuses and spends nothing.
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, magic), Cancel), HttpStatusCode.Forbidden, "auth.user_blocked");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = reset, password = NewPassword }), Cancel),
            HttpStatusCode.Forbidden, "auth.user_blocked");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{signedUp.UserId}/sessions", key, project, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.user_blocked");
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens"));

        // Sends answer 202 and queue nothing.
        var queued = await CountAsync(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendPasscode(project, email), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel)).StatusCode);
        Assert.Equal(queued, await CountAsync(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'"));
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens"));

        // Unblocking restores nothing, and the kept links work.
        var unblocked = await JsonAsync(await client.UpdateUserAsync(key, project, signedUp.UserId, new { blocked = false }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(unblocked.GetProperty("blocked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unblocked.GetProperty("blocked_at").ValueKind);
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        // The reset first: the magic link proves the email, which would spend an unproven user's reset link (spec 0021).
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = reset, password = NewPassword }), Cancel),
            HttpStatusCode.Created, Cancel);
        await client.SignInWithMagicLinkAsync(project, magic, Cancel);
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated' AND payload->>'blocked' = 'false'"));
    }

    // covers: AC-7
    [Fact]
    public async Task A_block_and_a_sign_in_in_parallel_never_leave_a_live_session()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, null, Cancel);
        for (var round = 0; round < 4; round++)
        {
            var email = NewEmail();
            var user = UserOf(await client.SignUpAsync(project, email, Cancel)).UserId;
            var signIn = client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel);
            var block = client.UpdateUserAsync(key, project, user, new { blocked = true }, Cancel);
            await Task.WhenAll(signIn, block);
            Assert.Equal(HttpStatusCode.OK, (await block).StatusCode);
            Assert.Contains((await signIn).StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Forbidden });
            var live = await ColumnAsync(owner,
                "SELECT s.id::text FROM auth.user_sessions s JOIN auth.users u ON u.id = s.user_id WHERE u.blocked_at IS NOT NULL", Cancel);
            Assert.Empty(live);
        }
    }

    // covers: AC-9
    [Fact]
    public async Task Both_surfaces_list_live_sessions_newest_first_and_end_one_or_all()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var first = await client.SignedInUserAsync(key, project, Cancel);
        var second = UserOf(await client.StartSessionAsync(key, project, first.UserId, Cancel));
        var third = UserOf(await client.StartSessionAsync(key, project, first.UserId, Cancel));

        var page = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{first.UserId}/sessions", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([third.SessionId, second.SessionId, first.SessionId], page.GetProperty("data").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        var viewerPage = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/auth/users/{first.UserId}/sessions?limit=2", admin, project), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(2, viewerPage.GetProperty("data").GetArrayLength());

        // A dry run ends nothing; a real end ends one.
        var dry = WithKey(HttpMethod.Delete, $"/v1/users/{first.UserId}/sessions/{second.SessionId}", key, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(204, envelope.GetProperty("status").GetInt32());
        Assert.Equal("user_session.ended", Assert.Single(envelope.GetProperty("effects").GetProperty("events").EnumerateArray()).GetProperty("type").GetString());
        Assert.Equal(3L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{first.UserId}/sessions/{second.SessionId}", key, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, second.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{first.UserId}/sessions/{second.SessionId}", key, project), Cancel),
            HttpStatusCode.NotFound, "user_session.not_found");

        // Another user's session is not this user's.
        var stranger = await client.SignedInUserAsync(key, project, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/auth/users/{first.UserId}/sessions/{stranger.SessionId}", admin, project), Cancel),
            HttpStatusCode.NotFound, "user_session.not_found");

        // The management twin ends the rest.
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/auth/users/{first.UserId}/sessions", admin, project), Cancel)).StatusCode);
        var empty = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{first.UserId}/sessions", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(empty.GetProperty("data").EnumerateArray());
        Assert.Equal(3L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'ended_by_server'"));
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user_session.ended' AND actor_type = 'api_key'"));
        Assert.Equal(2L, await CountAsync(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user_session.ended' AND actor_type = 'account'"));

        // An unknown user answers 404 on each.
        var unknown = UserId.New();
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{unknown}/sessions", key, project), Cancel), HttpStatusCode.NotFound, "user.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/auth/users/{unknown}/sessions", admin, project), Cancel),
            HttpStatusCode.NotFound, "user.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{unknown}/sessions/{third.SessionId}", key, project), Cancel),
            HttpStatusCode.NotFound, "user.not_found");
    }
}
