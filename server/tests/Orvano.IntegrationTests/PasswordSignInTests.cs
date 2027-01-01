using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Sign up and sign in with an email and a password (spec 0018, AC-1, AC-2, AC-5, AC-6).</summary>
public sealed class PasswordSignInTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_up_answers_a_session_for_a_new_password_user_with_its_events_and_audit_rows()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "  Ada@Example.COM ", password = UserPassword }), Cancel);

        Assert.Equal("/v1/auth/session", response.Headers.Location?.OriginalString);
        var tokens = await AuthTestSupport.JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Matches(RefreshPattern, tokens.GetProperty("refresh_token").GetString()!);
        Assert.False(string.IsNullOrEmpty(tokens.GetProperty("access_token").GetString()));
        Assert.Equal("password", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
        var user = tokens.GetProperty("user");
        var userId = user.GetProperty("id").GetString()!;
        Assert.Equal("Ada@Example.COM", user.GetProperty("email").GetString());
        Assert.True(user.GetProperty("has_password").GetBoolean());
        Assert.False(user.GetProperty("email_verified").GetBoolean());
        Assert.Equal(JsonValueKind.Null, user.GetProperty("email_verified_at").ValueKind);

        // The row: an Argon2id PHC string with the pinned settings, and its change time.
        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=1$", await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users WHERE core.typeid('usr', id) = $1", Cancel, userId), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_changed_at = created_at AND email_verified_at IS NULL", Cancel));

        // The events, each named for the new user, and their audit rows; none holds the email.
        var userGuid = Wire.Ids.UserId.Parse(userId, null).Value;
        Assert.Equal(["signing_key.created", "user.created", "user_session.created"],
            (await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE actor_type = 'user' AND actor_id = $1 ORDER BY type", Cancel, userGuid)));
        Assert.Equal(["{\"labels\": [], \"has_email\": true, \"has_password\": true}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'user.created'", Cancel));
        Assert.Equal(["password"], await ColumnAsync(owner, "SELECT diff->'after'->>'sign_in_method' FROM core.audit_events WHERE action = 'user_session.created'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE diff::text ILIKE '%ada@example%'", Cancel));

        // No redirect_url, no email.
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));

        // The access token works on the session endpoint.
        var access = tokens.GetProperty("access_token").GetString()!;
        var current = await AuthTestSupport.JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", access, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(current.GetProperty("user").GetProperty("has_password").GetBoolean());
    }

    [Fact]
    public async Task Sign_in_takes_the_email_in_any_case_and_answers_a_new_password_session()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var signedUp = UserOf(await client.SignUpAsync(project, "ada@example.com", Cancel));

        var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "  ADA@Example.com ", password = UserPassword }), Cancel);

        Assert.Equal("/v1/auth/session", response.Headers.Location?.OriginalString);
        var tokens = await AuthTestSupport.JsonAsync(response, HttpStatusCode.Created, Cancel);
        var signedIn = UserOf(tokens);
        Assert.Equal(signedUp.UserId, signedIn.UserId);
        Assert.NotEqual(signedUp.SessionId, signedIn.SessionId);
        Assert.Equal("password", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
        Assert.False(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions WHERE sign_in_method = 'password'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user_session.created'", Cancel));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", signedIn.AccessToken, project), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Sign_up_refuses_a_taken_email_in_the_same_project_but_not_in_another()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        await client.SignUpAsync(project, "ada@example.com", Cancel);
        await client.CreateUserAsync(key, project, Cancel, "grace@example.com");

        var taken = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "ADA@example.com", password = UserPassword }), Cancel),
            HttpStatusCode.Conflict, "user.email_taken");
        Assert.Contains("password reset", taken.GetProperty("hint").GetString()!, StringComparison.Ordinal);

        // A user a server key made, with no password, holds the email too.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "grace@example.com", password = UserPassword }), Cancel),
            HttpStatusCode.Conflict, "user.email_taken");

        await client.SignUpAsync(other, "ada@example.com", Cancel);
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.created' AND diff->'after'->>'has_password' = 'true'", Cancel));
    }

    [Theory]
    [InlineData("ada@example.com", "seven77", "password", "too_short")]
    [InlineData("ada@example.com", null, "password", "too_long")]
    [InlineData("ada@example.com", "ADA@example.com", "password", "invalid")]
    [InlineData("ada@example.com", "          ", "password", "invalid")]
    [InlineData("ada@example.com", "plum\torchard lantern", "password", "invalid")]
    [InlineData("not an email", "plum orchard lantern 42", "email", "invalid_format")]
    public async Task Sign_up_refuses_a_bad_email_or_password_and_writes_nothing(string email, string? password, string field, string code)
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email, password = password ?? new string('p', 257) }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var error = problem.GetProperty("errors").EnumerateArray().Single();
        Assert.Equal(field, error.GetProperty("field").GetString());
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    // U+FFFE is no character, so no text holding it has an NFKC form.
    [Theory]
    [InlineData("ada@example.com", "correct\uFFFEhorse", "password")]
    [InlineData("ada\uFFFE@example.com", UserPassword, "email")]
    public async Task Text_with_no_normal_form_is_refused_at_sign_up_and_matches_nobody_at_sign_in(string email, string password, string field)
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(field, Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        // With a user who has the email and with none: the same answer.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await client.SignUpAsync(project, "ada@example.com", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task Eight_characters_after_nfkc_is_enough_for_an_end_user()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        // U+FB03 is the "ffi" ligature: 3 characters as typed, 9 after NFKC.
        await client.SignUpAsync(project, "ada@example.com", Cancel, "ﬃﬃﬃ");
        await client.SignInWithPasswordAsync(project, "ada@example.com", Cancel, "ffiffiffi");
    }

    [Fact]
    public async Task A_dry_run_sign_up_checks_everything_and_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "taken@example.com", Cancel);
        var keys = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.signing_keys", Cancel);

        var dry = DryRun(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "ada@example.com", password = UserPassword }));
        var tokens = await DryRunResultAsync(await client.SendAsync(dry, Cancel));
        Assert.Equal(JsonValueKind.Null, tokens.GetProperty("access_token").ValueKind);
        Assert.Equal(JsonValueKind.Null, tokens.GetProperty("refresh_token").ValueKind);
        Assert.True(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());

        await ApiTestHost.ProblemAsync(await client.SendAsync(DryRun(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "taken@example.com", password = UserPassword })), Cancel),
            HttpStatusCode.Conflict, "user.email_taken");

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal(keys, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.signing_keys", Cancel));
    }

    [Fact]
    public async Task A_wrong_password_an_unknown_email_a_passwordless_user_and_a_malformed_email_answer_alike_with_one_verify_each()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);
        await client.CreateUserAsync(key, project, Cancel, "grace@example.com");
        var audits = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        string? body = null;
        foreach (var (email, password) in new[] { ("ada@example.com", "wrong password here"), ("nobody@example.com", UserPassword), ("grace@example.com", UserPassword), ("not an email", UserPassword) })
        {
            var verifies = hasher.Verifies;
            var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password }), Cancel);
            var problem = await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.invalid_credentials");
            Assert.Equal(verifies + 1, hasher.Verifies);
            var text = problem.GetProperty("detail").GetString() + problem.GetProperty("hint").GetString();
            body ??= text;
            Assert.Equal(body, text);
        }

        Assert.Equal(audits, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task With_every_slot_busy_and_the_queue_full_sign_in_answers_auth_busy()
    {
        using var hasher = new TestHasher();
        var (host, _, admin) = await StartAsync(hasher, new Dictionary<string, string> { ["Auth:Password:MaxConcurrentHashes"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        hasher.Block();

        // One runs and 8 wait; the 10th finds the queue full.
        var held = Enumerable.Range(0, 9).Select(i => client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = $"queued{i}@example.com", password = UserPassword }), Cancel)).ToList();
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the first hash to start");
        await Task.Delay(200, Cancel);

        var busy = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "tenth@example.com", password = UserPassword }), Cancel);
        await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "auth.busy");
        Assert.Equal("1", busy.Headers.GetValues("Retry-After").Single());

        hasher.Release();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task A_weaker_stored_hash_is_upgraded_on_the_next_sign_in_with_no_event()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);
        await ExecuteAsync(owner, "UPDATE auth.users SET password_hash = $1", Cancel, Argon2idPasswordHasher.HashWith(UserPassword, 19_456, 2));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        await client.SignInWithPasswordAsync(project, "ada@example.com", Cancel);

        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=1$", await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.users", Cancel), StringComparison.Ordinal);
        Assert.Equal(["user_session.created"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events ORDER BY id OFFSET $1", Cancel, events));
    }

    [Fact]
    public async Task A_dry_run_sign_in_verifies_and_starts_no_session()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);

        var tokens = await DryRunResultAsync(await client.SendAsync(DryRun(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = UserPassword })), Cancel));
        Assert.Equal(JsonValueKind.Null, tokens.GetProperty("access_token").ValueKind);
        await ApiTestHost.ProblemAsync(await client.SendAsync(DryRun(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = "wrong password here" })), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task Sign_up_and_sign_in_refuse_a_console_session_and_never_read_a_bearer_token()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);

        foreach (var path in new[] { "/v1/auth/password/sign_up", "/v1/auth/password/sign_in" })
        {
            var console = AuthTestSupport.Request(HttpMethod.Post, path, admin, new { email = "grace@example.com", password = UserPassword });
            console.Headers.Add("Orvano-Project", project);
            await ApiTestHost.ProblemAsync(await client.SendAsync(console, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        // An anonymous endpoint never reads a bearer token (spec 0016): a key sent along changes nothing.
        var tokens = await AuthTestSupport.JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/auth/password/sign_up", key, project, new { email = "grace@example.com", password = UserPassword }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.Equal("password", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
    }

    /// <summary>The handler's answer inside a dry run's envelope, after checking it would have been a 201.</summary>
    private static async Task<JsonElement> DryRunResultAsync(HttpResponseMessage response)
    {
        var envelope = await AuthTestSupport.JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, envelope.GetProperty("status").GetInt32());
        return envelope.GetProperty("result");
    }

    private static HttpRequestMessage DryRun(HttpRequestMessage request)
    {
        request.Headers.Add("Orvano-Dry-Run", "true");
        return request;
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(TestHasher? hasher = null, IReadOnlyDictionary<string, string>? more = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, more, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher));
            }
        });
}
