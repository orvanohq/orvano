using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The seven password operations honor <c>Idempotency-Key</c> (spec 0018, AC-17): a retry with the same key and body
/// runs nothing again. Sign up, sign in and reset answer a secret, which is never stored, so their retry answers
/// <c>409</c> <c>idempotency.response_unavailable</c>; the others replay the stored answer.
/// </summary>
public sealed class PasswordIdempotencyTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-17 (sign up, sign in and reset: the secret is not stored, nothing runs twice)
    [Fact]
    public async Task A_retried_sign_up_sign_in_or_reset_runs_nothing_again_and_answers_response_unavailable()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        await TwiceAsync(client, () => Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword }), HttpStatusCode.Created);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        await TwiceAsync(client, () => Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), HttpStatusCode.Created);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel);
        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        await TwiceAsync(client, () => Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token, password = NewPassword }), HttpStatusCode.Created);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.password_changed'", Cancel));
    }

    // covers: AC-17 (recovery, send verification, verify and change replay their stored answer)
    [Fact]
    public async Task A_retried_recovery_verification_verify_or_change_replays_the_first_answer()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var me = UserOf(await client.SignUpAsync(project, email, Cancel));

        var recovery = await TwiceAsync(client, () => Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), HttpStatusCode.Accepted);
        Assert.Equal("true", recovery.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.password_reset_requested'", Cancel));

        // Send the reset email in its own job pass, so the verification email below is surely the newest in Mailpit.
        await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        var send = await TwiceAsync(client, () => WithUser(HttpMethod.Post, "/v1/auth/email/verification", me.AccessToken, project, new { redirect_url = AppUrl }), HttpStatusCode.Accepted);
        Assert.Equal("true", send.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.verification_requested'", Cancel));

        var token = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2));
        var verify = await TwiceAsync(client, () => Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token }), HttpStatusCode.OK);
        Assert.Equal("true", verify.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.True((await JsonAsync(verify, HttpStatusCode.OK, Cancel)).GetProperty("email_verified").GetBoolean());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.email_verified'", Cancel));

        var change = await TwiceAsync(client, () => WithUser(HttpMethod.Post, "/v1/auth/password/change", me.AccessToken, project,
            new { current_password = UserPassword, new_password = NewPassword }), HttpStatusCode.NoContent);
        Assert.Equal("true", change.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.password_changed'", Cancel));
    }

    // Sends the request twice with one key; the first must answer expected, and the retry runs nothing again. A secret
    // answer is never stored, so its retry answers 409 idempotency.response_unavailable; any other is replayed.
    private static async Task<HttpResponseMessage> TwiceAsync(HttpClient client, Func<HttpRequestMessage> request, HttpStatusCode expected)
    {
        var key = Guid.NewGuid().ToString();
        var first = request();
        first.Headers.Add("Idempotency-Key", key);
        using var firstResponse = await client.SendAsync(first, Cancel);
        Assert.Equal(expected, firstResponse.StatusCode);
        Assert.False(firstResponse.Headers.Contains("Idempotency-Replayed"));

        var second = request();
        second.Headers.Add("Idempotency-Key", key);
        var secondResponse = await client.SendAsync(second, Cancel);
        if (expected == HttpStatusCode.Created)
        {
            await ApiTestHost.ProblemAsync(secondResponse, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        }
        else
        {
            Assert.Equal(expected, secondResponse.StatusCode);
        }

        return secondResponse;
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync() =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
}
