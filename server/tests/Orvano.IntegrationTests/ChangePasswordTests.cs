using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A signed in user changing their own password (spec 0018, AC-14, and its share of AC-2, AC-7 and AC-17).</summary>
public sealed class ChangePasswordTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Email = "ada@example.com";
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_change_keeps_the_callers_session_ends_every_other_one_and_writes_its_events()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));
        var phone = UserOf(await client.SignInWithPasswordAsync(project, Email, Cancel));
        var laptop = UserOf(await client.SignInWithPasswordAsync(project, Email, Cancel));
        var hash = await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel);

        var response = await client.SendAsync(Change(me.AccessToken, project, UserPassword, NewPassword), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotEqual(hash, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_changed_at > created_at", Cancel));
        Assert.Equal([me.SessionId], await ColumnAsync(owner, "SELECT core.typeid('uss', id) FROM auth.user_sessions", Cancel));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", me.AccessToken, project), Cancel)).StatusCode);
        foreach (var gone in new[] { phone, laptop })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", gone.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        }

        Assert.Equal(new[] { laptop.SessionId, phone.SessionId }.Order(StringComparer.Ordinal), (await ColumnAsync(owner, "SELECT payload->>'session_id' FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'password_changed'", Cancel)).Order(StringComparer.Ordinal));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user_session.ended' AND diff->'after'->>'reason' = 'password_changed'", Cancel));
        Assert.Equal(["{\"reason\": \"change\", \"sessions_ended\": 2}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'user.password_changed'", Cancel));
        Assert.Equal(["user.password_changed"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type = 'user.password_changed' AND actor_type = 'user'", Cancel));

        // The old password is gone, the new one signs in.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = Email, password = UserPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await client.SignInWithPasswordAsync(project, Email, Cancel, NewPassword);
    }

    [Fact]
    public async Task A_new_password_equal_to_the_current_one_is_allowed()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Change(me.AccessToken, project, UserPassword, UserPassword), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_refused_new_password_answers_400_before_the_attempt_is_counted_or_any_hash_runs()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));
        var (verifies, hashes) = (hasher.Verifies, hasher.Hashes);

        foreach (var (password, code) in new[] { ("short", "too_short"), ("ADA@example.com", "invalid"), ("        ", "invalid") })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Change(me.AccessToken, project, "wrong password here", password), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            var error = problem.GetProperty("errors")[0];
            Assert.Equal("new_password", error.GetProperty("field").GetString());
            Assert.Equal(code, error.GetProperty("code").GetString());
        }

        Assert.Equal((verifies, hashes), (hasher.Verifies, hasher.Hashes));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));
    }

    [Fact]
    public async Task A_wrong_current_password_answers_403_and_counts_toward_the_lock_shared_with_sign_in()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        for (var i = 0; i < 4; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Change(me.AccessToken, project, $"wrong password {i}", NewPassword), Cancel), HttpStatusCode.Forbidden, "auth.current_password_wrong");
        }

        // The 5th failure is a sign in: both count toward one lock.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = Email, password = "wrong password 5" }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        var verifies = hasher.Verifies;
        using (var locked = await client.SendAsync(Change(me.AccessToken, project, UserPassword, NewPassword), Cancel))
        {
            await ApiTestHost.ProblemAsync(locked, HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
            Assert.True(int.Parse(locked.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) >= 1);
        }

        Assert.Equal(verifies, hasher.Verifies);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task A_success_clears_the_count()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Change(me.AccessToken, project, "wrong password here", NewPassword), Cancel), HttpStatusCode.Forbidden, "auth.current_password_wrong");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Change(me.AccessToken, project, UserPassword, NewPassword), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));
    }

    [Fact]
    public async Task A_user_with_no_password_answers_409_password_not_set()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var server = await client.SignedInUserAsync(key, project, Cancel, "grace@example.com");

        await ApiTestHost.ProblemAsync(await client.SendAsync(Change(server.AccessToken, project, UserPassword, NewPassword), Cancel), HttpStatusCode.Conflict, "auth.password_not_set");
    }

    [Fact]
    public async Task A_key_or_a_console_session_gets_auth_forbidden()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/auth/password/change", key, project,
            new { current_password = UserPassword, new_password = NewPassword }), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var console = AuthTestSupport.Request(HttpMethod.Post, "/v1/auth/password/change", admin, new { current_password = UserPassword, new_password = NewPassword });
        console.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(console, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task A_dry_run_verifies_and_counts_but_changes_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var me = UserOf(await client.SignUpAsync(project, Email, Cancel));
        await client.SignInWithPasswordAsync(project, Email, Cancel);
        var hash = await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel);

        var wrong = Change(me.AccessToken, project, "wrong password here", NewPassword);
        wrong.Headers.Add("Orvano-Dry-Run", "true");
        await ApiTestHost.ProblemAsync(await client.SendAsync(wrong, Cancel), HttpStatusCode.Forbidden, "auth.current_password_wrong");
        Assert.Equal(1, await ScalarAsync<int>(owner, "SELECT failures FROM auth.user_sign_in_failures", Cancel));

        var right = Change(me.AccessToken, project, UserPassword, NewPassword);
        right.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await AuthTestSupport.JsonAsync(await client.SendAsync(right, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(204, envelope.GetProperty("status").GetInt32());

        Assert.Equal(hash, await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.password_changed'", Cancel));
    }

    private static HttpRequestMessage Change(string accessToken, string project, string current, string next) =>
        WithUser(HttpMethod.Post, "/v1/auth/password/change", accessToken, project, new { current_password = current, new_password = next });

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
