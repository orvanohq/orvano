using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Password reset by email: asking for the link and using it (spec 0018, AC-12, AC-13, and its share of AC-7).</summary>
public sealed class PasswordResetTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Recovery_answers_202_alike_for_a_known_and_an_unknown_email_and_only_the_known_one_writes()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var user = UserOf(await client.SignUpAsync(project, email, Cancel));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        using var unknown = await client.SendAsync(Recover(project, NewEmail()), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        using var known = await client.SendAsync(Recover(project, email.ToUpperInvariant()), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(Cancel), await known.Content.ReadAsStringAsync(Cancel));
        Assert.False(known.Headers.Contains("Retry-After"));

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens WHERE kind = 'password_reset' AND expires_at = created_at + interval '1 hour'", Cancel));
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT actor_type FROM core.outbox_events WHERE type = 'user.password_reset_requested'", Cancel));
        Assert.Equal(["anonymous|" + user.UserId], await ColumnAsync(owner, "SELECT actor_type || '|' || target_id FROM core.audit_events WHERE action = 'user.password_reset_requested'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE diff::text ILIKE '%' || $1 || '%'", Cancel, email));

        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        Assert.Contains("orvano_action=reset_password", link, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_request_within_five_minutes_sends_nothing_and_a_later_one_replaces_the_link()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);
        await client.SendAsync(Recover(project, email), Cancel);
        var first = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(project, email), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.password_reset_requested'", Cancel));

        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(project, email), Cancel)).StatusCode);
        var second = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Reset(project, TokenOf(first), NewPassword), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, TokenOf(second), NewPassword), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_reset_sets_the_password_ends_every_session_verifies_the_email_and_signs_in_anew()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var first = UserOf(await AuthTestSupport.JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email, password = UserPassword, redirect_url = AppUrl }), Cancel), HttpStatusCode.Created, Cancel));
        var second = UserOf(await client.SignInWithPasswordAsync(project, email, Cancel));
        await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        await client.SendAsync(Recover(project, email), Cancel);
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);

        var response = await client.SendAsync(Reset(project, TokenOf(link), NewPassword), Cancel);

        Assert.Equal("/v1/auth/session", response.Headers.Location?.OriginalString);
        var tokens = await AuthTestSupport.JsonAsync(response, HttpStatusCode.Created, Cancel);
        var fresh = UserOf(tokens);
        Assert.Equal(first.UserId, fresh.UserId);
        Assert.Equal("password", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
        Assert.True(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());

        foreach (var old in new[] { first, second })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", old.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, old.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        }

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", fresh.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));
        Assert.Equal(["password_reset"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        Assert.Equal(["{\"reason\": \"reset\", \"sessions_ended\": 2}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'user.password_changed'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'password_reset'", Cancel));

        // The old password is gone; the new one signs in; the link works once.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await client.SignInWithPasswordAsync(project, email, Cancel, NewPassword);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Reset(project, TokenOf(link), "another fine passphrase"), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
    }

    [Fact]
    public async Task A_user_made_by_a_server_key_gets_a_password_through_a_reset()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var server = await client.CreateUserAsync(key, project, Cancel, email);
        Assert.False(server.GetProperty("has_password").GetBoolean());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.Conflict, "user.email_taken");

        await client.SendAsync(Recover(project, email), Cancel);
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        var tokens = await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, TokenOf(link), NewPassword), Cancel), HttpStatusCode.Created, Cancel);

        Assert.True(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());
        await client.SignInWithPasswordAsync(project, email, Cancel, NewPassword);
    }

    [Fact]
    public async Task A_refused_password_answers_400_and_leaves_the_link_usable()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);
        await client.SendAsync(Recover(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));

        foreach (var (password, code) in new[] { ("short", "too_short"), (email, "invalid") })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Reset(project, token, password), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("password", problem.GetProperty("errors")[0].GetProperty("field").GetString());
            Assert.Equal(code, problem.GetProperty("errors")[0].GetProperty("code").GetString());
        }

        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, token, NewPassword), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task An_expired_link_answers_400()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);
        await client.SendAsync(Recover(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));

        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Reset(project, token, NewPassword), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
    }

    [Fact]
    public async Task A_completed_reset_lifts_the_failure_lock()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);
        for (var i = 0; i < 5; i++)
        {
            using var _ = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = $"wrong password {i}" }), Cancel);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        await client.SendAsync(Recover(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, token, NewPassword), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));
        await client.SignInWithPasswordAsync(project, email, Cancel, NewPassword);
    }

    [Fact]
    public async Task Dry_runs_check_everything_write_nothing_and_keep_the_link()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);

        var dryRecover = Recover(project, email);
        dryRecover.Headers.Add("Orvano-Dry-Run", "true");
        var recovered = await AuthTestSupport.JsonAsync(await client.SendAsync(dryRecover, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(202, recovered.GetProperty("status").GetInt32());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));

        await client.SendAsync(Recover(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        var hash = await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel);
        var dryReset = Reset(project, token, NewPassword);
        dryReset.Headers.Add("Orvano-Dry-Run", "true");
        var reset = await AuthTestSupport.JsonAsync(await client.SendAsync(dryReset, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, reset.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("result").GetProperty("access_token").ValueKind);

        Assert.Equal(hash, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, token, NewPassword), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task Without_smtp_recovery_answers_409_and_a_bad_body_answers_400()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Recover(project, NewEmail()), Cancel), HttpStatusCode.Conflict, "auth.email_not_configured");
        var bad = await ApiTestHost.ProblemAsync(await client.SendAsync(Recover(project, "not an email"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("email", bad.GetProperty("errors")[0].GetProperty("field").GetString());
        var link = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project,
            new { email = NewEmail(), redirect_url = "https://evil.example.com/" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("origin_not_registered", link.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    private static HttpRequestMessage Recover(string project, string email) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl });

    private static HttpRequestMessage Reset(string project, string token, string password) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token, password });

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });
}
