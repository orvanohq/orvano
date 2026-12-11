using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The verification link: sign up with a link, sending again, and verifying (spec 0018, AC-8 to AC-11).</summary>
public sealed class EmailVerificationTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_up_with_a_redirect_url_emails_a_link_that_verifies_the_email_once_and_starts_no_session()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        var signedUp = await AuthTestSupport.JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email, password = UserPassword, redirect_url = AppUrl + "#top" }), Cancel), HttpStatusCode.Created, Cancel);
        var user = UserOf(signedUp);
        Assert.False(signedUp.GetProperty("user").GetProperty("email_verified").GetBoolean());

        // The token is stored only as its hash; the job holds the link sealed.
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens WHERE kind = 'verification' AND length(token_hash) = 32 AND expires_at = created_at + interval '1 day'", Cancel));
        Assert.Equal(["expires_at"], await ColumnAsync(owner, "SELECT (SELECT string_agg(k, ',') FROM jsonb_object_keys(diff->'after') k) FROM core.audit_events WHERE action = 'user.verification_requested'", Cancel));

        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        Assert.StartsWith("https://app.example.com/auth/callback?from=email&orvano_token=ore_", link, StringComparison.Ordinal);
        Assert.EndsWith("&orvano_action=verify_email#top", link, StringComparison.Ordinal);
        var sessions = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel);

        var verified = await AuthTestSupport.JsonAsync(await client.SendAsync(Verify(project, TokenOf(link)), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(user.UserId, verified.GetProperty("id").GetString());
        Assert.True(verified.GetProperty("email_verified").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, verified.GetProperty("email_verified_at").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));
        Assert.Equal(sessions, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal(["{\"after\": {\"via\": \"link\", \"email_verified\": true}, \"before\": {\"email_verified\": false}}"],
            await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.email_verified'", Cancel));
        Assert.Equal(["user"], await ColumnAsync(owner, "SELECT actor_type FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));

        // The link works once.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, TokenOf(link)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        var current = await AuthTestSupport.JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(current.GetProperty("user").GetProperty("email_verified").GetBoolean());
    }

    [Fact]
    public async Task Without_smtp_a_sign_up_with_a_link_answers_409_and_makes_no_user()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, NewEmail(), AppUrl), Cancel), HttpStatusCode.Conflict, "auth.email_not_configured");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    [Theory]
    [InlineData("https://evil.example.com/cb", "origin_not_registered")]
    [InlineData("https://app.example.com:8443/cb", "origin_not_registered")]
    [InlineData("http://app.example.com/cb", "origin_not_registered")]
    [InlineData("/auth/callback", "invalid_format")]
    [InlineData("ftp://app.example.com/cb", "invalid_format")]
    [InlineData("https://user:pw@app.example.com/cb", "invalid_format")]
    [InlineData("https://app.example.com/a b", "invalid_format")]
    [InlineData("https://app.example.com\\cb", "invalid_format")]
    [InlineData("https://app.example.com./cb", "invalid_format")]
    [InlineData("LONG", "too_long")]
    public async Task A_bad_redirect_url_answers_400_before_any_write(string url, string code)
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var redirect = url == "LONG" ? "https://app.example.com/cb?x=" + new string('a', 2000) : url;

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, NewEmail(), redirect), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var error = problem.GetProperty("errors")[0];
        Assert.Equal("redirect_url", error.GetProperty("field").GetString());
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    [Fact]
    public async Task A_link_on_a_loopback_platform_with_no_port_takes_any_port()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.CreatePlatformAsync(admin, project, "web", "http://localhost", Cancel);
        await client.SaveSmtpAsync(admin, EmailTestSupport.PlainSettings(mailpit.Mailpit), Cancel);

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(SignUp(project, NewEmail(), "http://localhost:5173/verify"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_taken_email_with_a_link_queues_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, email, AppUrl), Cancel), HttpStatusCode.Conflict, "user.email_taken");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));
    }

    [Fact]
    public async Task Sending_again_waits_a_minute_then_replaces_the_link_and_voids_the_old_one()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var user = UserOf(await AuthTestSupport.JsonAsync(await client.SendAsync(SignUp(project, email, AppUrl), Cancel), HttpStatusCode.Created, Cancel));
        var first = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        var jobs = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        clock.Advance(TimeSpan.FromSeconds(20));
        using (var early = await client.SendAsync(Resend(user.AccessToken, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Accepted, early.StatusCode);
            Assert.Equal("40", early.Headers.GetValues("Retry-After").Single());
        }

        Assert.Equal(jobs, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        clock.Advance(TimeSpan.FromSeconds(41));
        using (var again = await client.SendAsync(Resend(user.AccessToken, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
            Assert.False(again.Headers.Contains("Retry-After"));
        }

        var second = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        Assert.NotEqual(TokenOf(first), TokenOf(second));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.verification_requested'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, TokenOf(first)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        await AuthTestSupport.JsonAsync(await client.SendAsync(Verify(project, TokenOf(second)), Cancel), HttpStatusCode.OK, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Resend(user.AccessToken, project), Cancel), HttpStatusCode.Conflict, "auth.email_already_verified");
    }

    [Fact]
    public async Task An_expired_link_another_projects_link_and_a_link_to_a_changed_address_all_answer_400()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (other, _) = await client.LinkProjectAsync(admin, null, Cancel, "Other");

        var expiring = NewEmail();
        await client.SendAsync(SignUp(project, expiring, AppUrl), Cancel);
        var moved = NewEmail();
        await client.SendAsync(SignUp(project, moved, AppUrl), Cancel);
        var expiringLink = await host.LinkToAsync(mailpit.Mailpit, expiring, Cancel);
        var movedLink = await host.LinkToAsync(mailpit.Mailpit, moved, Cancel);

        // Another project's header never finds this project's token.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(other, TokenOf(movedLink)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");

        // The address the link went to is no longer the user's.
        await ExecuteAsync(owner, "UPDATE auth.users SET email = 'new-' || email, email_normalized = 'new-' || email_normalized WHERE email_normalized = $1", Cancel, moved);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, TokenOf(movedLink)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");

        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, TokenOf(expiringLink)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE email_verified_at IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task A_malformed_token_is_never_counted_but_sixty_unknown_ones_lock_the_address_out()
    {
        var (host, _, admin) = await StartAsync(configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        const string Peer = "203.0.113.77";

        for (var i = 0; i < 70; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, "not-a-token", Peer), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        }

        for (var i = 0; i < 60; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, "ore_" + new string('0', 47) + (i % 10), Peer), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        }

        using var limited = await client.SendAsync(Verify(project, "ore_" + new string('1', 48), Peer), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task A_key_gets_403_and_a_user_with_no_email_gets_409()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var nameless = await client.SignedInUserAsync(key, project, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/auth/email/verification", key, project, new { redirect_url = AppUrl }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Resend(nameless.AccessToken, project), Cancel), HttpStatusCode.Conflict, "user.email_missing");
    }

    [Fact]
    public async Task A_dry_run_verify_checks_the_token_and_keeps_it()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SignUp(project, email, AppUrl), Cancel);
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        var dry = Verify(project, TokenOf(link));
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await AuthTestSupport.JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("result").GetProperty("email_verified").GetBoolean());

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE email_verified_at IS NOT NULL", Cancel));
        await AuthTestSupport.JsonAsync(await client.SendAsync(Verify(project, TokenOf(link)), Cancel), HttpStatusCode.OK, Cancel);
    }

    private static HttpRequestMessage SignUp(string project, string email, string redirectUrl) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword, redirect_url = redirectUrl });

    private static HttpRequestMessage Verify(string project, string token, string? peer = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token }, peer);

    private static HttpRequestMessage Resend(string accessToken, string project) =>
        WithUser(HttpMethod.Post, "/v1/auth/email/verification", accessToken, project, new { redirect_url = AppUrl });

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null, Action<IServiceCollection>? configure = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }

            configure?.Invoke(services);
        });
}
