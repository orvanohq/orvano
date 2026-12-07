using System.Net;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A proven inbox clears a password set before the email was proven, and only then (spec 0021, AC-9).</summary>
public sealed class PasswordlessSignInTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_password_set_before_the_email_was_proven_is_cleared_with_every_old_session_and_email_token()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        // A squatter signs up with the owner's email (a verification link goes out, unused) and signs in again.
        var first = UserOf(await AuthTestSupport.JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email, password = UserPassword, redirect_url = AppUrl }), Cancel), HttpStatusCode.Created, Cancel));
        var second = UserOf(await client.SignInWithPasswordAsync(project, email, Cancel));
        await host.LinkToAsync(mailpit.Mailpit, email, Cancel);

        // The owner signs in from the inbox.
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        var tokens = await client.SignInWithPasscodeAsync(project, email, code, Cancel);

        var owned = UserOf(tokens);
        Assert.Equal(first.UserId, owned.UserId);
        Assert.False(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());
        Assert.True(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());
        foreach (var old in new[] { first, second })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", old.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        }

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", owned.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.email_tokens", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_hash IS NULL AND password_changed_at IS NULL AND email_verified_at IS NOT NULL", Cancel));
        Assert.Equal(["{\"reason\": \"cleared\", \"sessions_ended\": 2}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'user.password_changed'", Cancel));
        Assert.Equal(["cleared|2"], await ColumnAsync(owner, "SELECT (payload->>'reason') || '|' || (payload->>'sessions_ended') FROM core.outbox_events WHERE type = 'user.password_changed'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'password_cleared'", Cancel));
        Assert.Equal(["passcode"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));

        // The squatter's password no longer signs in.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task A_verified_password_user_keeps_the_password_and_every_session()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var first = UserOf(await AuthTestSupport.JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email, password = UserPassword, redirect_url = AppUrl }), Cancel), HttpStatusCode.Created, Cancel));
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        await AuthTestSupport.JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token = TokenOf(link) }), Cancel), HttpStatusCode.OK, Cancel);

        await client.SendAsync(SendMagicLink(project, email), Cancel);
        var magic = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        var tokens = await client.SignInWithMagicLinkAsync(project, TokenOf(magic), Cancel);

        Assert.True(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", first.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.password_changed'", Cancel));
        Assert.Equal(["link"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        await client.SignInWithPasswordAsync(project, email, Cancel);
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync() =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
}
