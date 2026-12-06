using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Races between the password flows end consistently (spec 0018, AC-15).</summary>
public sealed class PasswordRaceTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_sign_ups_with_one_email_give_one_201_and_one_409()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.ProjectWithKeyAsync(admin, Cancel);
        var email = NewEmail();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            using var client = host.Client();
            using var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword }), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], statuses.Order());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    [Fact]
    public async Task Two_resets_with_one_token_give_one_201_and_one_400()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await setup.SignUpAsync(project, email, Cancel);
        await setup.SendAsync(Recover(project, email), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));

        var statuses = await Task.WhenAll(new[] { NewPassword, "another fine passphrase" }.Select(async password =>
        {
            using var client = host.Client();
            using var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token, password }), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], statuses.Order());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.password_changed'", Cancel));
    }

    [Fact]
    public async Task A_verify_after_a_reset_answers_400_and_a_reset_after_a_verify_still_works()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);

        // Reset first: it deletes every token of the user, so the verification link is spent.
        var first = NewEmail();
        await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = first, password = UserPassword, redirect_url = AppUrl }), Cancel);
        var verifyLink = await host.LinkToAsync(mailpit.Mailpit, first, Cancel);
        await client.SendAsync(Recover(project, first), Cancel);
        var resetLink = await host.LinkToAsync(mailpit.Mailpit, first, Cancel, count: 2);
        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, TokenOf(resetLink)), Cancel), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Verify(project, TokenOf(verifyLink)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");

        // Verify first: the reset link is untouched.
        var second = NewEmail();
        await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = second, password = UserPassword, redirect_url = AppUrl }), Cancel);
        var verifyLink2 = await host.LinkToAsync(mailpit.Mailpit, second, Cancel);
        await client.SendAsync(Recover(project, second), Cancel);
        var resetLink2 = await host.LinkToAsync(mailpit.Mailpit, second, Cancel, count: 2);
        await AuthTestSupport.JsonAsync(await client.SendAsync(Verify(project, TokenOf(verifyLink2)), Cancel), HttpStatusCode.OK, Cancel);
        await AuthTestSupport.JsonAsync(await client.SendAsync(Reset(project, TokenOf(resetLink2)), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_sign_in_whose_password_was_replaced_while_it_hashed_answers_401_and_upgrades_nothing()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var email = NewEmail();
        await client.SignUpAsync(project, email, Cancel);

        // A weaker stored hash, so the sign in would also upgrade it.
        await ExecuteAsync(owner, "UPDATE auth.users SET password_hash = $1", Cancel, Argon2idPasswordHasher.HashWith(UserPassword, 19_456, 2));
        var sessions = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel);
        hasher.Block();
        var signIn = client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel);
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the verify to start");

        // A reset commits while the sign in is in the hasher.
        var replaced = Argon2idPasswordHasher.HashWith(NewPassword, 65_536, 3);
        await ExecuteAsync(owner, "UPDATE auth.users SET password_hash = $1", Cancel, replaced);
        hasher.Release();

        await ApiTestHost.ProblemAsync(await signIn, HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(replaced, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel));
        Assert.Equal(sessions, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task A_change_whose_password_was_replaced_while_it_hashed_answers_403()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, NewEmail(), Cancel));

        hasher.Block();
        var change = client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", me.AccessToken, project,
            new { current_password = UserPassword, new_password = NewPassword }), Cancel);
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the verify to start");
        var replaced = Argon2idPasswordHasher.HashWith("another fine passphrase", 65_536, 3);
        await ExecuteAsync(owner, "UPDATE auth.users SET password_hash = $1", Cancel, replaced);
        hasher.Release();

        await ApiTestHost.ProblemAsync(await change, HttpStatusCode.Forbidden, "auth.current_password_wrong");
        Assert.Equal(replaced, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel));
    }

    private static HttpRequestMessage Recover(string project, string email) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl });

    private static HttpRequestMessage Reset(string project, string token) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token, password = NewPassword });

    private static HttpRequestMessage Verify(string project, string token) =>
        Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token });

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(TestHasher? hasher = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher));
            }
        });
}
