using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Console password recovery and reset by email (spec 0024, AC-10 to AC-14).</summary>
public sealed partial class AccountResetTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string MemberPassword = "another horse battery staple";
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"r{Guid.NewGuid():N}@reset.example.com";

    /// <summary>A host with a developer whose email is new, then SMTP to Mailpit (saved after the join, so no invite email goes to it).</summary>
    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, string Email, TestSession Member)> StartAsync(bool smtp = true,
        IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null)
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, more, configure);
        var client = host.Client();
        var email = NewEmail();
        var (_, member) = await host.JoinAsync(admin, "developer", Cancel, email);
        if (smtp)
        {
            await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        }

        return (host, owner, admin, client, email, member);
    }

    private static HttpRequestMessage Recover(string email) =>
        new(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email }) };

    private static HttpRequestMessage Reset(string token, string password = NewPassword, TestSession? cookieOf = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token, password }) };
        if (cookieOf is not null)
        {
            request.Headers.Add("Cookie", $"{CookieName}={cookieOf.Cookie}");
        }

        return request;
    }

    private async Task<string> TokenToAsync(OrvanoAppFactory host, string email, int count = 1)
    {
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var message = await mailpit.Mailpit.Client.NewestToAsync(email, count, Cancel);
        return ResetLink().Match(message.GetProperty("Text").GetString()!).Groups[1].Value;
    }

    [GeneratedRegex(@"https://orvano\.test/console/reset-password/#(orc_[0-9a-hjkmnp-tv-z]{48})")]
    private static partial Regex ResetLink();

    [Fact]
    public async Task A_reset_link_sets_the_password_ends_every_session_and_signs_in()
    {
        var (host, owner, admin, client, email, member) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var other = await host.SignInAsync(Cancel, email, MemberPassword);

        // A signed in browser asks without a CSRF token: the cookie is ignored.
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Request(HttpMethod.Post, "/v1/account/password/recovery", admin, new { email = email.ToUpperInvariant() }, csrf: false), Cancel)).StatusCode);
        var accountId = member.Body.GetProperty("account").GetProperty("id").GetString()!;
        Assert.Equal([accountId], await ColumnAsync(owner, "SELECT payload->>'account_id' FROM core.outbox_events WHERE type = 'account.password_reset_requested'", Cancel));
        Assert.Equal(["anonymous|" + accountId], await ColumnAsync(owner, "SELECT actor_type || '|' || target_id FROM core.audit_events WHERE action = 'account.password_reset_requested'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action LIKE 'account.%' AND diff::text ILIKE '%' || $1 || '%'", Cancel, email));

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(email, Cancel);
        Assert.Equal("Reset your Orvano password", message.GetProperty("Subject").GetString());
        Assert.Equal("auth@orvano.example.com", message.GetProperty("From").GetProperty("Address").GetString());
        var text = message.GetProperty("Text").GetString()!;
        Assert.Contains($"Someone asked to reset the password of {email} on {Organization}'s Orvano.", text, StringComparison.Ordinal);
        Assert.Contains("This link expires in 60 minutes.", text, StringComparison.Ordinal);
        Assert.Contains("If you didn't ask for this, you can ignore this email. Your password is unchanged.", text, StringComparison.Ordinal);
        var token = ResetLink().Match(text).Groups[1].Value;
        Assert.NotEmpty(token);

        // The admin's cookie rides along: that browser's session of another account ends too.
        using var reset = await client.SendAsync(Reset(token, cookieOf: admin), Cancel);
        var session = await SessionFromAsync(reset, HttpStatusCode.Created, Cancel);
        Assert.Equal("/v1/account/session", reset.Headers.Location?.ToString());
        Assert.Equal(email, session.Body.GetProperty("account").GetProperty("email").GetString());
        Assert.Equal("developer", session.Body.GetProperty("role").GetString());

        Assert.Equal(["{\"via\": \"email\", \"sessions_ended\": 2}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'account.password_reset'", Cancel));
        Assert.Equal(["email|2"], await ColumnAsync(owner, "SELECT (payload->>'via') || '|' || (payload->>'sessions_ended') FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));
        Assert.Equal(["1"], await ColumnAsync(owner, $"SELECT payload->>'sessions_ended' FROM core.outbox_events WHERE type = 'account.signed_in' AND payload->>'account_id' = '{accountId}' ORDER BY occurred_at DESC LIMIT 1", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        foreach (var old in new[] { member, other, admin })
        {
            await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", old), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        }

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel)).StatusCode);
        await ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email, password = MemberPassword }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await host.SignInAsync(Cancel, email, NewPassword);

        // The link works once.
        await ProblemAsync(await client.SendAsync(Reset(token, "yet another passphrase"), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
    }

    [Fact]
    public async Task Recovery_answers_202_alike_and_sends_at_most_one_link_every_15_minutes()
    {
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        var unknown = NewEmail();
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(unknown), Cancel)).StatusCode);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));

        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        var first = await TokenToAsync(host, email);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.account_messages WHERE kind = 'password_reset'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'account.password_reset_requested'", Cancel));

        // 16 minutes on, a new link replaces the old one, which stops working.
        await ExecuteAsync(owner, "UPDATE auth.account_password_resets SET created_at = created_at - interval '16 minutes'", Cancel);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        var second = await TokenToAsync(host, email, count: 2);
        Assert.NotEqual(first, second);
        await ProblemAsync(await client.SendAsync(Reset(first), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Reset(second), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Recovery_refuses_a_bad_email_and_an_instance_without_smtp()
    {
        var (host, owner, _, client, email, _) = await StartAsync(smtp: false);
        await using var _h = host;
        using var _c = client;

        var problem = await ProblemAsync(await client.SendAsync(Recover(email), Cancel), HttpStatusCode.Conflict, "account.email_not_configured");
        Assert.Contains("account reset-password", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Recover("not an email"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
    }

    [Fact]
    public async Task A_bad_expired_or_weak_reset_answers_400_and_a_weak_password_keeps_the_token()
    {
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SendAsync(Recover(email), Cancel);
        var token = await TokenToAsync(host, email);

        await ProblemAsync(await client.SendAsync(Reset("orc_short"), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
        await ProblemAsync(await client.SendAsync(Reset("ore_" + token[4..]), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
        await ProblemAsync(await client.SendAsync(Reset("orc_" + new string('7', 48)), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");

        var weak = await ProblemAsync(await client.SendAsync(Reset(token, "short"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("password", weak.GetProperty("errors")[0].GetProperty("field").GetString());
        var sameAsEmail = await ProblemAsync(await client.SendAsync(Reset(token, email), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("password", sameAsEmail.GetProperty("errors")[0].GetProperty("field").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        await ExecuteAsync(owner, "UPDATE auth.account_password_resets SET created_at = now() - interval '2 hours', expires_at = now() - interval '1 second'", Cancel);
        await ProblemAsync(await client.SendAsync(Reset(token), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
    }

    [Fact]
    public async Task Failed_lookups_from_one_address_are_limited_to_60_a_minute()
    {
        var (host, _, _, client, _, _) = await StartAsync(smtp: false, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var _c = client;
        var unknown = "orc_" + new string('7', 48);

        for (var i = 0; i < 60; i++)
        {
            await ProblemAsync(await client.SendAsync(Reset(unknown), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");
        }

        using var limited = await client.SendAsync(Reset(unknown), Cancel);
        await ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
    }

    [Fact]
    public async Task A_dry_run_reset_writes_nothing_and_keeps_the_token()
    {
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SendAsync(Recover(email), Cancel);
        var token = await TokenToAsync(host, email);

        using var dry = Reset(token);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        using var response = await client.SendAsync(dry, Cancel);
        var envelope = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Null(SetCookie(response));
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("result").GetProperty("csrf_token").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Reset(token), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_password_change_the_host_command_and_the_trim_remove_the_reset_row()
    {
        var (host, owner, _, client, email, member) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        // A password change spends the emailed link.
        await client.SendAsync(Recover(email), Cancel);
        var token = await TokenToAsync(host, email);
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", member, new { current_password = MemberPassword, new_password = NewPassword }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        await ProblemAsync(await client.SendAsync(Reset(token, "yet another passphrase"), Cancel), HttpStatusCode.BadRequest, "account.reset_token_invalid");

        // So does the host command, which says how in its event.
        await ExecuteAsync(owner, "UPDATE auth.account_password_resets SET created_at = created_at - interval '16 minutes'", Cancel);
        await client.SendAsync(Recover(email), Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        var (code, _, error) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", email, "--password-stdin"], "a command line passphrase");
        Assert.True(code == 0, error);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        Assert.Equal(["command"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));
        Assert.Equal(["{\"via\": \"command\", \"sessions_ended\": 1}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'account.password_reset'", Cancel));

        // The daily trim deletes expired rows only.
        await client.SendAsync(Recover(email), Cancel);
        await ExecuteAsync(owner, "UPDATE auth.account_password_resets SET created_at = now() - interval '2 hours', expires_at = now() - interval '1 minute'", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(AuthJobs.TrimSessions, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task Recovery_and_reset_take_only_the_public_url_or_an_allowed_origin()
    {
        var (host, owner, _, client, email, _) = await StartAsync(more: new Dictionary<string, string> { ["Auth:AllowedOrigins:0"] = "http://localhost:3000" });
        await using var _h = host;
        using var _c = client;

        // The request's own origin is not enough here: only the public URL's, or one on the allowed list.
        foreach (var (origin, fetchSite) in new[] { ("http://localhost", (string?)null), ("https://evil.example", null), (OrvanoAppFactory.TestPublicUrl, "cross-site") })
        {
            foreach (var request in new[] { Recover(email), Reset("orc_" + new string('0', 48)) })
            {
                using var _r = request;
                request.Headers.Add("Origin", origin);
                if (fetchSite is not null)
                {
                    request.Headers.Add("Sec-Fetch-Site", fetchSite);
                }

                await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
            }
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        using var publicOrigin = Recover(email);
        publicOrigin.Headers.Add("Origin", "HTTPS://Orvano.Test:443");
        publicOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(publicOrigin, Cancel)).StatusCode);
        var token = await TokenToAsync(host, email);

        using var allowed = Reset(token);
        allowed.Headers.Add("Origin", "http://localhost:3000");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(allowed, Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_reset_over_plain_http_to_a_public_host_answers_https_required_and_keeps_the_token()
    {
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        var token = await TokenToAsync(host, email);

        using var plain = ApiTestHost.Request(HttpMethod.Post, "/v1/account/password/reset", new { token, password = NewPassword }, peer: "10.0.0.5");
        plain.Headers.Host = "orvano.example.com";
        plain.Headers.Add("X-Forwarded-Proto", "http");
        await ProblemAsync(await client.SendAsync(plain, Cancel), HttpStatusCode.BadRequest, "auth.https_required");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        using var https = ApiTestHost.Request(HttpMethod.Post, "/v1/account/password/reset", new { token, password = NewPassword }, peer: "10.0.0.5");
        https.Headers.Host = "orvano.example.com";
        https.Headers.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(https, Cancel)).StatusCode);
    }

    [Fact]
    public async Task Two_resets_with_one_token_at_once_give_one_201()
    {
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        var token = await TokenToAsync(host, email);

        using var first = Reset(token, "first quiet harbor 21");
        using var second = Reset(token, "second amber lantern 32");
        var answers = await Task.WhenAll(client.SendAsync(first, Cancel), client.SendAsync(second, Cancel));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], answers.Select(a => a.StatusCode).Order());
        var loser = answers.Single(a => a.StatusCode == HttpStatusCode.BadRequest);
        await ProblemAsync(loser, HttpStatusCode.BadRequest, "account.reset_token_invalid");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));
        foreach (var answer in answers)
        {
            answer.Dispose();
        }
    }

    [Fact]
    public async Task A_breached_password_answers_400_and_keeps_the_token()
    {
        // covers: AC-12 (the console password rules, with the breached check, apply to a reset)
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(NewPassword)) };
        var (host, owner, _, client, email, _) = await StartAsync(more: BreachTestSupport.On(), configure: services => services.UseFakeRange(range));
        await using var _h = host;
        using var _c = client;
        await client.SendAsync(Recover(email), Cancel);
        var token = await TokenToAsync(host, email);

        var problem = await ProblemAsync(await client.SendAsync(Reset(token), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal("password", error.GetProperty("field").GetString());
        Assert.Equal("breached", error.GetProperty("code").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Reset(token, "yet another passphrase"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_reset_clears_the_accounts_sign_in_lock()
    {
        // covers: AC-12 (after the commit the reset clears the sign in lock)
        var (host, owner, _, client, email, _) = await StartAsync(more: new Dictionary<string, string> { ["Auth:SignIn:MaxFailures"] = "2" });
        await using var _h = host;
        using var _c = client;
        for (var i = 0; i < 2; i++)
        {
            await ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email, password = "not the right passphrase" }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        await ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email, password = MemberPassword }, Cancel), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");

        await client.SendAsync(Recover(email), Cancel);
        var token = await TokenToAsync(host, email);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Reset(token), Cancel)).StatusCode);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures", Cancel));
        await host.SignInAsync(Cancel, email, NewPassword);
    }

    [Fact]
    public async Task Deleting_the_account_removes_its_reset_row()
    {
        // covers: AC-14 (cascade)
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SendAsync(Recover(email), Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));

        var account = Guid.Parse(await ScalarAsync<string>(owner, "SELECT id::text FROM auth.accounts WHERE email = $1", Cancel, email) ?? throw new InvalidOperationException("No account."));
        await ExecuteAsync(owner, "DELETE FROM auth.accounts WHERE id = $1", Cancel, account);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
    }

    [Fact]
    public async Task A_recovery_dry_run_answers_202_and_commits_nothing()
    {
        // covers: AC-10 (dry run: the envelope of spec 0006 with the real 202 inside)
        var (host, owner, _, client, email, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        using var dry = Recover(email);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        using var response = await client.SendAsync(dry, Cancel);
        var envelope = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Equal(202, envelope.GetProperty("status").GetInt32());

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_password_resets", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        // The real request after it still sends a link.
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Recover(email), Cancel)).StatusCode);
        Assert.NotEmpty(await TokenToAsync(host, email));
    }

    [Fact]
    public async Task A_sign_in_or_password_change_that_verified_the_old_password_while_a_reset_committed_is_refused()
    {
        // covers: AC-12 (the account row lock and the hash check)
        using var hasher = new TestHasher();
        var (host, owner, _, client, email, member) = await StartAsync(configure: services => services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher)));
        await using var _h = host;
        using var _c = client;
        var sessions = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel);

        hasher.Block();
        var signIn = client.PostAsJsonAsync("/v1/account/sessions", new { email, password = MemberPassword }, Cancel);
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the sign in to verify");
        var replaced = Argon2idPasswordHasher.HashWith(NewPassword, 65_536, 3);
        await ExecuteAsync(owner, "UPDATE auth.accounts SET password_hash = $1 WHERE email = $2", Cancel, replaced, email);
        hasher.Release();

        await ProblemAsync(await signIn, HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(sessions, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));

        // A change that verified the hash now replaced is refused too, and the newer hash stays.
        hasher.Block();
        var change = client.SendAsync(Request(HttpMethod.Patch, "/v1/account", member, new { current_password = NewPassword, new_password = "a change that lost the race" }), Cancel);
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the change to verify");
        var newer = Argon2idPasswordHasher.HashWith("the reset that won the race", 65_536, 3);
        await ExecuteAsync(owner, "UPDATE auth.accounts SET password_hash = $1 WHERE email = $2", Cancel, newer, email);
        hasher.Release();

        await ProblemAsync(await change, HttpStatusCode.Forbidden, "account.current_password_wrong");
        Assert.Equal(newer, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.accounts WHERE email = $1", Cancel, email));
    }
}
