using System.Net;
using System.Text.Json;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Swapping the one time code for a session: find, join or create (spec 0022, AC-7 to AC-11).</summary>
public sealed class OAuthSignInTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_verified_email_joins_the_user_who_has_it()
    {
        var (host, owner, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var existing = await client.CreateUserIdAsync(key, project, Cancel, stub.Account.Email);
        await ExecuteAsync(owner, "UPDATE auth.users SET email_verified_at = now()", Cancel);

        var tokens = await client.SignInWithOAuthAsync(stub, project, "google", Cancel);

        Assert.Equal(existing, UserOf(tokens).UserId);
        Assert.Single(tokens.GetProperty("user").GetProperty("identities").EnumerateArray());
        Assert.Equal(["google|false"], await ColumnAsync(owner,
            "SELECT (payload->>'provider') || '|' || (payload->>'new_user') FROM core.outbox_events WHERE type = 'user.identity_linked'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
    }

    [Fact]
    public async Task Joining_an_unproven_password_user_proves_the_email_clears_the_password_and_ends_its_sessions()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var squatter = UserOf(await client.SignUpAsync(project, stub.Account.Email!, Cancel));

        var tokens = await client.SignInWithOAuthAsync(stub, project, "apple", Cancel);

        Assert.Equal(squatter.UserId, UserOf(tokens).UserId);
        Assert.False(tokens.GetProperty("user").GetProperty("has_password").GetBoolean());
        Assert.True(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", squatter.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        Assert.Equal(["apple"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        Assert.Equal(["cleared"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'user.password_changed'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = stub.Account.Email, password = UserPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task An_unverified_provider_email_neither_joins_nor_creates_a_user()
    {
        var (host, owner, client, project, key, stub) = await StartAsync(OAuthTestSupport.NewAccount(verified: false));
        await using var _h = host;
        using var _c = client;
        await client.CreateUserIdAsync(key, project, Cancel, stub.Account.Email);
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Forbidden, "auth.oauth_email_unverified");

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Fact]
    public async Task A_user_with_another_account_of_the_provider_is_not_joined()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var email = stub.Account.Email;
        await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        stub.Account = stub.Account with { Subject = $"sub-{Guid.NewGuid():N}" };
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Conflict, "auth.identity_conflict");

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
        Assert.Equal(email, stub.Account.Email);
    }

    [Fact]
    public async Task Create_user_false_refuses_a_new_account_and_still_signs_in_a_known_one()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel, createUser: false);

        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Forbidden, "auth.oauth_no_account");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        await client.SignInWithOAuthAsync(stub, project, "google", Cancel, createUser: false);
    }

    [Fact]
    public async Task A_provider_turned_off_before_the_sign_in_is_refused()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var admin = await host.SignInAsync(Cancel);
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Conflict, "auth.oauth_provider_disabled");
    }

    [Fact]
    public async Task A_code_works_once_only_in_its_project_and_only_with_its_verifier()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var admin = await host.SignInAsync(Cancel);
        var (other, _) = await client.OAuthProjectAsync(admin, Cancel, "Other");

        // Bad format and an unknown code.
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, "nope", Pkce.New().Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, "ore_" + new string('7', 48), Pkce.New().Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");

        // Another project's header never finds the code.
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(other, code, pkce.Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");

        // A wrong verifier burns the code, so the right one fails after.
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, Pkce.New().Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));

        // A used code fails the second time.
        pkce = Pkce.New();
        code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        await JsonAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");
    }

    [Fact]
    public async Task A_dry_run_answers_no_tokens_and_keeps_the_code()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        using var dry = OAuthSignIn(project, code, pkce.Verifier);
        dry.Headers.Add("Orvano-Dry-Run", "true");

        var body = await DryRunResultAsync(await client.SendAsync(dry, Cancel), 201, Cancel);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("access_token").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("refresh_token").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        await JsonAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_console_session_is_refused_and_a_bearer_key_is_never_read()
    {
        var (host, _, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/auth/oauth/google", new { redirect_url = AppUrl, code_challenge = pkce.Challenge }),
            ("/v1/auth/oauth/sign_in", new { code, code_verifier = pkce.Verifier }),
        })
        {
            using var console = AuthTestSupport.Request(HttpMethod.Post, path, _admin!, body);
            console.Headers.Add("Orvano-Project", project);
            await ApiTestHost.ProblemAsync(await client.SendAsync(console, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        // An anonymous endpoint never reads a bearer token (spec 0016): a key sent along changes nothing.
        var tokens = await JsonAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, "/v1/auth/oauth/sign_in", key, project, new { code, code_verifier = pkce.Verifier }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.Equal("google", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
    }

    private TestSession? _admin;

    // covers: spec 0027 AC-7
    [Fact]
    public async Task A_blocked_user_is_refused_by_the_code_and_the_native_token_and_only_the_code_is_spent()
    {
        var (host, owner, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var user = UserOf(await client.SignInWithOAuthAsync(stub, project, "google", Cancel)).UserId;
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { blocked = true }, Cancel)).StatusCode);

        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        // A dry run answers the same and keeps the code.
        using (var dry = OAuthSignIn(project, code, pkce.Verifier))
        {
            dry.Headers.Add("Orvano-Dry-Run", "true");
            await ApiTestHost.ProblemAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.Forbidden, "auth.user_blocked");
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Forbidden, "auth.user_blocked");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));

        var (idToken, nonce) = NativeToken(stub, "google");
        await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel), HttpStatusCode.Forbidden, "auth.user_blocked");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        // Unblocked, the same native token works: the refusal recorded nothing.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { blocked = false }, Cancel)).StatusCode);
        Assert.Equal(user, UserOf(await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel), HttpStatusCode.Created, Cancel)).UserId);
    }

    // covers: spec 0027 AC-10
    [Fact]
    public async Task An_admin_removes_an_identity_but_never_the_last_way_in_and_the_provider_links_again()
    {
        var (host, owner, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var tokens = await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        var user = UserOf(tokens).UserId;
        var identity = tokens.GetProperty("user").GetProperty("identities")[0].GetProperty("id").GetString()!;

        await ApiTestHost.ProblemAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user}/identities/{Orvano.Wire.Ids.UserIdentityId.New()}", key, project), Cancel),
            HttpStatusCode.NotFound, "user.identity_not_found");

        // With no email the identity is the only way in.
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { email = (string?)null }, Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user}/identities/{identity}", key, project), Cancel),
            HttpStatusCode.Conflict, "user.last_sign_in_method");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));

        // With an email back, it goes.
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { email = stub.Account.Email }, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user}/identities/{identity}", key, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
        Assert.Equal(["google"], await ColumnAsync(owner, "SELECT payload->>'provider' FROM core.outbox_events WHERE type = 'user.identity_removed'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.identity_removed'", Cancel));

        // A new address arrives unverified; verified again, Google joins the user by it and links anew (spec 0022).
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user, new { email_verified = true }, Cancel)).StatusCode);
        Assert.Equal(user, UserOf(await client.SignInWithOAuthAsync(stub, project, "google", Cancel)).UserId);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
    }

    // covers: spec 0027 AC-14
    [Fact]
    public async Task Closed_sign_ups_refuse_a_new_provider_user_on_both_routes_but_join_an_existing_one()
    {
        var (host, owner, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await JsonAsync(await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/auth/sign_in_methods", _admin!, project, new { sign_up = false }), Cancel),
            HttpStatusCode.OK, Cancel);

        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Forbidden, "auth.sign_up_disabled");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
        var (idToken, nonce) = NativeToken(stub, "apple");
        await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "apple", idToken, nonce), Cancel), HttpStatusCode.Forbidden, "auth.sign_up_disabled");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        // A verified user with the email is joined as before.
        var existing = await client.CreateUserIdAsync(key, project, Cancel, stub.Account.Email);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, existing, new { email_verified = true }, Cancel)).StatusCode);
        Assert.Equal(existing, UserOf(await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "apple", idToken, nonce), Cancel), HttpStatusCode.Created, Cancel)).UserId);
    }

    private async Task<(OrvanoAppFactory Host, string Owner, HttpClient Client, string Project, string Key, OidcStub.OidcStub Stub)> StartAsync(StubAccount? account = null)
    {
        var stub = oidc.Reset(account);
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        _admin = admin;
        var client = host.Client();
        var (project, key) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        return (host, owner, client, project, key, stub);
    }
}
