using System.Net;
using System.Net.Http.Json;
using Orvano.Modules.Auth.EmailLinks;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Each limited endpoint counts against its limits at its place in the check order (spec 0026, AC-4 to AC-9, AC-11).</summary>
public sealed class AuthLimitFlowTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Six_sends_to_one_email_from_six_addresses_refuse_the_sixth_the_same_for_an_email_with_or_without_a_user()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);

        foreach (var email in new[] { "ada@example.com", "nobody@example.com" })
        {
            // The magic link, the passcode and the recovery share one budget per email. No SMTP: each counts first.
            var sends = new Func<string, HttpRequestMessage>[]
            {
                peer => WithPeer(SendMagicLink(project, email), peer),
                peer => WithPeer(SendPasscode(project, email), peer),
                peer => Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }, peer),
                peer => WithPeer(SendMagicLink(project, email.ToUpperInvariant()), peer),
                peer => WithPeer(SendPasscode(project, email), peer),
            };
            for (var i = 0; i < sends.Length; i++)
            {
                await ApiTestHost.ProblemAsync(await client.SendAsync(sends[i]($"10.1.{email.Length}.{i}"), Cancel), HttpStatusCode.Conflict, "auth.email_not_configured");
            }

            using var refused = await client.SendAsync(WithPeer(SendMagicLink(project, email), $"10.1.{email.Length}.9"), Cancel);
            var problem = await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.rate_limited");
            Assert.Contains("for this email", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(email, problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("3600", refused.Headers.GetValues("Retry-After").Single());
        }
    }

    [Fact]
    public async Task The_21st_send_from_one_address_is_refused_and_does_not_count_for_its_email()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);

        for (var i = 0; i < 20; i++)
        {
            using var _ = await client.SendAsync(WithPeer(SendPasscode(project, $"user{i}@example.com"), "10.2.0.1"), Cancel);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithPeer(SendPasscode(project, "grace@example.com"), "10.2.0.1"), Cancel),
            HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // grace@ was not counted: from other addresses she still has her full 5.
        for (var i = 0; i < 5; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithPeer(SendPasscode(project, "grace@example.com"), $"10.2.1.{i}"), Cancel),
                HttpStatusCode.Conflict, "auth.email_not_configured");
        }
    }

    [Fact]
    public async Task A_sign_up_counts_per_address_and_per_email_before_the_taken_check()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        await client.SignUpAsync(project, "ada@example.com", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, "ada@example.com", $"10.3.0.{i}"), Cancel), HttpStatusCode.Conflict, "user.email_taken");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, "ada@example.com", "10.3.0.9"), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // A weak password is refused after the limit, so it counts too.
        for (var i = 0; i < 20; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, $"user{i}@example.com", "10.3.1.1", "short"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignUp(project, "late@example.com", "10.3.1.1"), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");
    }

    [Fact]
    public async Task Token_and_code_sign_ins_count_per_address_after_their_shape_checks()
    {
        var (host, _, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Limits:Defaults:SignInPerIp:Max"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        var cases = new (Func<string, HttpRequestMessage> Request, string Code)[]
        {
            (peer => MagicLinkSignIn(project, EmailToken.Generate().Reveal(), peer), "auth.email_token_invalid"),
            (peer => Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = EmailToken.Generate().Reveal(), password = UserPassword }, peer), "auth.email_token_invalid"),
            (peer => Anonymous(HttpMethod.Post, "/v1/auth/oauth/sign_in", project, new { code = EmailToken.Generate().Reveal(), code_verifier = new string('a', 43) }, peer), "auth.oauth_code_invalid"),
        };
        for (var c = 0; c < cases.Length; c++)
        {
            var peer = $"10.4.0.{c}";

            // A malformed token is refused before the limit and counts nothing.
            await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, "not a token", peer), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");
            for (var i = 0; i < 2; i++)
            {
                await ApiTestHost.ProblemAsync(await client.SendAsync(cases[c].Request(peer), Cancel), HttpStatusCode.BadRequest, cases[c].Code);
            }

            await ApiTestHost.ProblemAsync(await client.SendAsync(cases[c].Request(peer), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");
        }
    }

    [Fact]
    public async Task A_passcode_sign_in_counts_per_email_from_any_address_with_or_without_a_code()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        for (var i = 0; i < 10; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, "ada@example.com", "123456", $"10.5.0.{i}"), Cancel),
                HttpStatusCode.BadRequest, "auth.passcode_invalid");
        }

        using var refused = await client.SendAsync(PasscodeSignIn(project, "ADA@example.com", "123456", "10.5.1.1"), Cancel);
        var problem = await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.rate_limited");
        Assert.Contains("for this email", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("900", refused.Headers.GetValues("Retry-After").Single());
    }

    [Fact]
    public async Task A_password_change_and_a_verification_resend_count_against_their_limits()
    {
        var (host, _, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Limits:Defaults:SignInPerIp:Max"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        var user = UserOf(await client.SignUpAsync(project, "ada@example.com", Cancel));

        var change = new { current_password = "not the password", new_password = "a brand new password" };
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", user.AccessToken, project, change, "10.6.0.1"), Cancel),
            HttpStatusCode.Forbidden, "auth.current_password_wrong");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", user.AccessToken, project, change, "10.6.0.1"), Cancel),
            HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // The resend is keyed by the user's stored email: 5 an hour from any address.
        for (var i = 0; i < 5; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/email/verification", user.AccessToken, project, new { redirect_url = AppUrl }, $"10.6.1.{i}"), Cancel),
                HttpStatusCode.Conflict, "auth.email_not_configured");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/email/verification", user.AccessToken, project, new { redirect_url = AppUrl }, "10.6.2.1"), Cancel),
            HttpStatusCode.TooManyRequests, "auth.rate_limited");
    }

    [Fact]
    public async Task A_verified_users_resend_answers_409_first_and_never_counts()
    {
        var (host, owner, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Limits:Defaults:EmailPerEmail:Max"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        var user = UserOf(await client.SignUpAsync(project, "ada@example.com", Cancel));
        await ExecuteAsync(owner, "UPDATE auth.users SET email_verified_at = now() WHERE email_normalized = 'ada@example.com'", Cancel);

        // With a budget of one, a counted resend would answer 429 the second time: none does.
        for (var i = 0; i < 3; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/email/verification", user.AccessToken, project, new { redirect_url = AppUrl }, $"10.7.0.{i}"), Cancel),
                HttpStatusCode.Conflict, "auth.email_already_verified");
        }
    }

    [Fact]
    public async Task The_console_recovery_counts_instance_wide_per_address_and_per_email_the_same_for_an_unknown_email()
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        for (var i = 0; i < 5; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Recover("nobody@example.com", $"10.7.0.{i}"), Cancel), HttpStatusCode.Conflict, "account.email_not_configured");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(Recover("Nobody@example.com", "10.7.0.9"), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");

        for (var i = 0; i < 10; i++)
        {
            using var _ = await client.SendAsync(Recover($"user{i}@example.com", "10.7.1.1"), Cancel);
        }

        using var refused = await client.SendAsync(Recover("late@example.com", "10.7.1.1"), Cancel);
        var problem = await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.rate_limited");
        Assert.Contains("from this address", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    private static HttpRequestMessage Recover(string email, string peer)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email }) };
        request.Headers.Add(ApiTestHost.PeerHeader, peer);
        return request;
    }

    private static HttpRequestMessage SignUp(string project, string email, string peer, string password = UserPassword) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password }, peer);

    private static HttpRequestMessage WithPeer(HttpRequestMessage request, string peer)
    {
        request.Headers.Add(ApiTestHost.PeerHeader, peer);
        return request;
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = new Dictionary<string, string>(more ?? new Dictionary<string, string>()) { ["Auth:Limits:Enabled"] = "true" };
        return ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
    }
}
