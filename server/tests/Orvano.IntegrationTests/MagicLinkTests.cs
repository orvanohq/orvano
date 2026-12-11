using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Magic links: the send, the link, the sign in and every refusal (spec 0021, AC-1 to AC-5 and AC-12).</summary>
public sealed class MagicLinkTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_link_for_a_new_email_creates_a_verified_user_without_a_password_on_first_use()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        using var sent = await client.SendAsync(SendMagicLink(project, "  " + email.ToUpperInvariant() + " "), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        Assert.Equal(string.Empty, await sent.Content.ReadAsStringAsync(Cancel));
        Assert.False(sent.Headers.Contains("Retry-After"));

        Assert.Equal(1L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM auth.sign_in_tokens WHERE kind = 'magic_link' AND email_normalized = $1 AND create_user AND failed_attempts = 0 AND expires_at = created_at + interval '15 minutes' AND octet_length(token_hash) = 32",
            Cancel, email));
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT actor_type FROM core.outbox_events WHERE type = 'magic_link.requested'", Cancel));
        Assert.Equal(["true|true"], await ColumnAsync(owner, "SELECT (payload->>'user_id' IS NULL)::text || '|' || (payload->>'create_user') FROM core.outbox_events WHERE type = 'magic_link.requested'", Cancel));
        var audit = await ColumnAsync(owner, "SELECT actor_type || '|' || target_type || '|' || target_id || '|' || (diff->'after'->>'new_email') FROM core.audit_events WHERE action = 'magic_link.requested'", Cancel);
        Assert.Single(audit);
        Assert.StartsWith("anonymous|email|eml_", audit[0], StringComparison.Ordinal);
        Assert.EndsWith("|true", audit[0], StringComparison.Ordinal);

        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        Assert.Contains("orvano_action=magic_link", link, StringComparison.Ordinal);
        Assert.Contains("from=email", link, StringComparison.Ordinal);

        using var response = await client.SendAsync(MagicLinkSignIn(project, TokenOf(link)), Cancel);
        Assert.Equal("/v1/auth/session", response.Headers.Location?.OriginalString);
        var tokens = await AuthTestSupport.JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Equal("magic_link", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
        var user = tokens.GetProperty("user");
        Assert.Equal(email, user.GetProperty("email").GetString(), ignoreCase: true);
        Assert.True(user.GetProperty("email_verified").GetBoolean());
        Assert.False(user.GetProperty("has_password").GetBoolean());
        var signedIn = UserOf(tokens);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", signedIn.AccessToken, project), Cancel)).StatusCode);

        // user.created (no password), user.email_verified via magic_link and the session, each named by the new user.
        Assert.Equal(["{\"labels\": [], \"has_email\": true, \"has_password\": false}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'user.created'", Cancel));
        Assert.Equal(["magic_link"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        Assert.Equal(3L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.outbox_events WHERE type IN ('user.created', 'user.email_verified', 'user_session.created') AND actor_type = 'user' AND core.typeid('usr', actor_id) = $1",
            Cancel, signedIn.UserId));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));

        // It works once.
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, TokenOf(link)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
    }

    [Fact]
    public async Task A_link_for_a_known_user_signs_them_in_verifies_the_email_and_keeps_their_sessions()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var server = await client.SignedInUserAsync(key, project, Cancel, email);

        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, email), Cancel)).StatusCode);
        Assert.Equal(["anonymous|user|" + server.UserId], await ColumnAsync(owner,
            "SELECT actor_type || '|' || target_type || '|' || target_id FROM core.audit_events WHERE action = 'magic_link.requested'", Cancel));
        Assert.Equal([server.UserId], await ColumnAsync(owner, "SELECT payload->>'user_id' FROM core.outbox_events WHERE type = 'magic_link.requested'", Cancel));
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        var tokens = await client.SignInWithMagicLinkAsync(project, TokenOf(link), Cancel);

        Assert.Equal(server.UserId, UserOf(tokens).UserId);
        Assert.True(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", server.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.created' AND actor_type = 'user'", Cancel));
    }

    [Fact]
    public async Task Create_user_false_sends_nothing_for_an_unknown_email_and_its_token_never_creates_a_user()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        using var unknown = await client.SendAsync(SendMagicLink(project, NewEmail(), createUser: false), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.False(unknown.Headers.Contains("Retry-After"));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));

        // A known user gets the link; when the user is gone by the time it is used, it creates no one.
        var email = NewEmail();
        await client.CreateUserAsync(key, project, Cancel, email);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, email, createUser: false), Cancel)).StatusCode);
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        await ExecuteAsync(owner, "DELETE FROM auth.users", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, TokenOf(link)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    [Fact]
    public async Task A_second_send_within_a_minute_answers_retry_after_and_its_replay_repeats_it_then_a_later_one_replaces_the_link()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendMagicLink(project, email), Cancel);
        var first = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        clock.Advance(TimeSpan.FromSeconds(20));
        var key = Guid.NewGuid().ToString();
        var request = SendMagicLink(project, email);
        request.Headers.Add("Idempotency-Key", key);
        using var early = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, early.StatusCode);
        Assert.Equal("40", early.Headers.GetValues("Retry-After").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'magic_link.requested'", Cancel));

        var replay = SendMagicLink(project, email);
        replay.Headers.Add("Idempotency-Key", key);
        using var replayed = await client.SendAsync(replay, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, replayed.StatusCode);
        Assert.Equal("true", replayed.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal("40", replayed.Headers.GetValues("Retry-After").Single());

        clock.Advance(TimeSpan.FromSeconds(41));
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, email), Cancel)).StatusCode);
        var second = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        Assert.NotEqual(TokenOf(first), TokenOf(second));

        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, TokenOf(first)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        await client.SignInWithMagicLinkAsync(project, TokenOf(second), Cancel);
    }

    [Fact]
    public async Task An_expired_a_malformed_and_another_projects_link_answer_400()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (other, _) = await client.LinkProjectAsync(admin, null, Cancel, "Other");
        var email = NewEmail();
        await client.SendAsync(SendMagicLink(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(other, token), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, token.ToUpperInvariant()), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, " " + token), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");

        clock.Advance(TimeSpan.FromMinutes(15));
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, token), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
    }

    [Fact]
    public async Task Every_unknown_link_counts_and_the_61st_answers_429()
    {
        var (host, _, admin) = await StartAsync(configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        const string Peer = "203.0.113.78";

        // A malformed token is refused before the limiter and counts nothing.
        for (var i = 0; i < 70; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, "not-a-token", Peer), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
        }

        for (var i = 0; i < 60; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, "ore_" + new string('0', 47) + (i % 10), Peer), Cancel),
                HttpStatusCode.BadRequest, "auth.email_token_invalid");
        }

        using var limited = await client.SendAsync(MagicLinkSignIn(project, "ore_" + new string('1', 48), Peer), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task A_bad_body_and_missing_smtp_are_refused_before_anything_is_written()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);

        var email = await ApiTestHost.ProblemAsync(await client.SendAsync(SendMagicLink(project, "not an email"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("email", email.GetProperty("errors")[0].GetProperty("field").GetString());
        var origin = await ApiTestHost.ProblemAsync(await client.SendAsync(SendMagicLink(project, NewEmail(), redirectUrl: "https://evil.example.com/"), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("origin_not_registered", origin.GetProperty("errors")[0].GetProperty("code").GetString());
        // Off contract on purpose: create_user is a boolean.
        using var flag = await client.SendAsync(ContractCheck.Skip(SendMagicLink(project, NewEmail(), createUser: "yes")), Cancel);
        var flagProblem = await ApiTestHost.ProblemAsync(flag, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("create_user", flagProblem.GetRawText(), StringComparison.Ordinal);

        await ApiTestHost.ProblemAsync(await client.SendAsync(SendMagicLink(project, NewEmail()), Cancel), HttpStatusCode.Conflict, "auth.email_not_configured");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'magic_link.requested'", Cancel));
    }

    [Fact]
    public async Task Dry_runs_check_everything_and_keep_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        var sent = await AuthTestSupport.JsonAsync(await client.SendAsync(DryRun(SendMagicLink(project, email)), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(202, sent.GetProperty("status").GetInt32());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel));

        await client.SendAsync(SendMagicLink(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        var signedIn = await AuthTestSupport.JsonAsync(await client.SendAsync(DryRun(MagicLinkSignIn(project, token)), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, signedIn.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, signedIn.GetProperty("result").GetProperty("access_token").ValueKind);
        Assert.Equal(JsonValueKind.Null, signedIn.GetProperty("result").GetProperty("refresh_token").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.signing_keys", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));

        await client.SignInWithMagicLinkAsync(project, token, Cancel);
    }

    [Fact]
    public async Task Every_passwordless_operation_refuses_a_console_session()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var bodies = new (string Path, object Body)[]
        {
            ("/v1/auth/magic_link", new { email = NewEmail(), redirect_url = AppUrl }),
            ("/v1/auth/magic_link/sign_in", new { token = "ore_" + new string('0', 48) }),
            ("/v1/auth/passcode", new { email = NewEmail() }),
            ("/v1/auth/passcode/sign_in", new { email = NewEmail(), code = "123456" }),
        };

        foreach (var (path, body) in bodies)
        {
            var console = AuthTestSupport.Request(HttpMethod.Post, path, admin, body);
            console.Headers.Add("Orvano-Project", project);
            await ApiTestHost.ProblemAsync(await client.SendAsync(console, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }
    }

    private static HttpRequestMessage DryRun(HttpRequestMessage request)
    {
        request.Headers.Add("Orvano-Dry-Run", "true");
        return request;
    }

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
