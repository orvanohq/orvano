using System.Net;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Races between the passwordless flows, and with password sign up and sign in, end consistently (spec 0021, AC-10).</summary>
public sealed class PasswordlessRaceTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_sign_ins_with_one_link_or_one_code_give_one_201_and_one_400()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var linked = NewEmail();
        await setup.SendAsync(SendMagicLink(project, linked), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, linked, Cancel));
        var coded = NewEmail();
        await setup.SendAsync(SendPasscode(project, coded), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, coded, Cancel);

        foreach (var make in new Func<HttpRequestMessage>[] { () => MagicLinkSignIn(project, token), () => PasscodeSignIn(project, coded, code) })
        {
            var statuses = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                using var client = host.Client();
                using var response = await client.SendAsync(make(), Cancel);
                return response.StatusCode;
            }));
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], statuses.Order());
        }

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task A_link_and_a_code_for_one_new_email_at_once_make_one_user_and_never_deadlock()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await setup.SendAsync(SendMagicLink(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        await setup.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel, count: 2);

        var statuses = await Task.WhenAll(new Func<HttpRequestMessage>[] { () => MagicLinkSignIn(project, token), () => PasscodeSignIn(project, email, code) }.Select(async make =>
        {
            using var client = host.Client();
            using var response = await client.SendAsync(make(), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], statuses.Order());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));
    }

    [Fact]
    public async Task A_passcode_sign_in_beside_a_password_sign_up_gives_one_user_and_a_retry_clears_the_unproven_password()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await setup.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);

        var answers = await Task.WhenAll(
            Send(host, PasscodeSignIn(project, email, code)),
            Send(host, Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword })));

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        var (passcode, signUp) = (answers[0], answers[1]);
        Assert.Contains(passcode, new[] { HttpStatusCode.Created, HttpStatusCode.ServiceUnavailable });
        Assert.Contains(signUp, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict });
        if (passcode == HttpStatusCode.ServiceUnavailable)
        {
            // The sign up won between the two reads: the code still works, and the retry clears the unproven password.
            var tokens = await setup.SignInWithPasscodeAsync(project, email, code, Cancel);
            Assert.False(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());
        }

        // Whichever order: the inbox was proven last or first, and no password set before that proof survives it.
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE email_verified_at IS NOT NULL", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_hash IS NOT NULL AND password_changed_at < email_verified_at", Cancel));
    }

    [Fact]
    public async Task A_clear_racing_a_password_sign_in_never_leaves_a_session_it_should_have_ended()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await setup.SignUpAsync(project, email, Cancel);
        await setup.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);

        var answers = await Task.WhenAll(
            Send(host, PasscodeSignIn(project, email, code)),
            Send(host, Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword })));

        Assert.Equal(HttpStatusCode.Created, answers[0]);
        Assert.Contains(answers[1], new[] { HttpStatusCode.Created, HttpStatusCode.Unauthorized });
        Assert.Equal(["passcode"], await ColumnAsync(owner, "SELECT sign_in_method FROM auth.user_sessions", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_hash IS NOT NULL", Cancel));
    }

    private static async Task<HttpStatusCode> Send(OrvanoAppFactory host, HttpRequestMessage request)
    {
        using var client = host.Client();
        using var response = await client.SendAsync(request, Cancel);
        return response.StatusCode;
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync() =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
}
