using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Sessions, the cookie, CSRF, deny by default, surfaces, sign out and account changes (spec 0010, AC-8 to AC-14).</summary>
public sealed class SessionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // AC-8

    [Fact]
    public async Task A_session_ends_after_seven_idle_days_and_thirty_days_of_steady_use()
    {
        var clock = new ManualClock();
        var (factory, _, idle) = await StartClaimedAsync(clock);
        await using var _f = factory;
        using var client = factory.Client();
        var steady = await factory.SignInAsync(Cancel);

        clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", steady), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", idle), Cancel), HttpStatusCode.Unauthorized, "auth.required");

        // Steady use: never idle for 7 days, yet the session ends 30 days after it started.
        foreach (var gap in new[] { 0, 6, 6, 6, 4 })
        {
            clock.Advance(TimeSpan.FromDays(gap));
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", steady), Cancel)).StatusCode);
        }

        clock.Advance(TimeSpan.FromDays(2));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", steady), Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    [Fact]
    public async Task Last_seen_is_written_at_most_every_five_minutes()
    {
        var clock = new ManualClock();
        var (factory, owner, session) = await StartClaimedAsync(clock);
        await using var _f = factory;
        using var client = factory.Client();
        var created = await ScalarAsync<DateTime>(owner, "SELECT last_seen_at FROM auth.account_sessions", Cancel);

        clock.Advance(TimeSpan.FromMinutes(4));
        await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel);
        Assert.Equal(created, await ScalarAsync<DateTime>(owner, "SELECT last_seen_at FROM auth.account_sessions", Cancel));

        clock.Advance(TimeSpan.FromMinutes(2));
        await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel);
        Assert.Equal(created.AddMinutes(6), await ScalarAsync<DateTime>(owner, "SELECT last_seen_at FROM auth.account_sessions", Cancel));
    }

    // The shortest idle timeout, and one just above the 5 minutes between two writes at the longer ones.
    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 4)]
    public async Task A_session_in_use_outlives_a_short_idle_timeout_and_an_idle_one_still_ends(int idleMinutes, int gapMinutes)
    {
        var clock = new ManualClock();
        var (factory, _, session) = await StartClaimedAsync(clock, new Dictionary<string, string> { ["Auth:Sessions:IdleTimeout"] = $"00:0{idleMinutes}:00" });
        await using var _f = factory;
        using var client = factory.Client();

        for (var minute = 0; minute < 20; minute += gapMinutes)
        {
            clock.Advance(TimeSpan.FromMinutes(gapMinutes));
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel)).StatusCode);
        }

        clock.Advance(TimeSpan.FromMinutes(idleMinutes));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task A_malformed_or_unknown_cookie_answers_401_and_is_cleared(string cookie)
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session with { Cookie = cookie }), Cancel);

        await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.required");
        Assert.StartsWith($"{CookieName}=; Path=/; Max-Age=0", SetCookie(response), StringComparison.Ordinal);
        Assert.Equal(32, await ScalarAsync<int>(owner, "SELECT length(token_hash) FROM auth.account_sessions", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE position(convert_to($1, 'UTF8') in token_hash) > 0", Cancel, session.Cookie[..10]));
    }

    [Fact]
    public async Task The_newest_session_past_the_cap_ends_the_oldest()
    {
        var (factory, owner, first) = await StartClaimedAsync(more: new Dictionary<string, string> { ["Auth:Sessions:MaxPerAccount"] = "2" });
        await using var _f = factory;
        using var client = factory.Client();
        await factory.SignInAsync(Cancel);

        await factory.SignInAsync(Cancel);

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", first), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        Assert.Equal("1", await ScalarAsync<string>(owner, "SELECT payload->>'sessions_ended' FROM core.outbox_events WHERE type = 'account.signed_in' ORDER BY seq DESC LIMIT 1", Cancel));
    }

    [Fact]
    public async Task With_the_database_stopped_the_contract_and_setup_status_still_answer_a_request_with_a_cookie()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (factory, _, session) = await StartClaimedAsync(owner: owner);
        await using var _f = factory;
        using var client = factory.Client();
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{new Npgsql.NpgsqlConnectionStringBuilder(owner).Database}\" ALLOW_CONNECTIONS false", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid()", Cancel, new Npgsql.NpgsqlConnectionStringBuilder(owner).Database!);
        Npgsql.NpgsqlConnection.ClearAllPools();

        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/contract/errors", session), Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/setup", session), Cancel)).StatusCode);
        }
        finally
        {
            await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{new Npgsql.NpgsqlConnectionStringBuilder(owner).Database}\" ALLOW_CONNECTIONS true", Cancel);
        }
    }

    // AC-9

    [Fact]
    public async Task The_cookie_is_host_only_secure_http_only_strict_and_ends_with_the_session()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.WaitForSetupAsync();
        using var client = factory.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/setup/claim") { Content = JsonContent.Create(ClaimBody()) };
        request.Headers.Add("Idempotency-Key", "claim-1");

        using var response = await client.SendAsync(request, Cancel);

        var line = SetCookie(response)!;
        Assert.Matches($"^{CookieName}=[A-Za-z0-9_-]{{43}}; Path=/; Max-Age=(2591999|2592000); Secure; HttpOnly; SameSite=Strict$", line);
        Assert.DoesNotContain("Domain", line, StringComparison.OrdinalIgnoreCase);
        var token = CookieValue(line);
        Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.DoesNotContain(token, factory.Logs.AllText, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.idempotency_keys WHERE response_body IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task Claim_and_sign_in_over_plain_http_to_a_public_host_answer_https_required()
    {
        var (factory, _, _) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        foreach (var (path, body) in new[] { ("/v1/setup/claim", ClaimBody()), ("/v1/account/sessions", (object)new { email = Email, password = Password }) })
        {
            using var request = ApiTestHost.Request(HttpMethod.Post, path, body, peer: "10.0.0.5");
            request.Headers.Host = "orvano.example.com";
            request.Headers.Add("X-Forwarded-Proto", "http");
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "auth.https_required");
        }

        using var https = ApiTestHost.Request(HttpMethod.Post, "/v1/account/sessions", new { email = Email, password = Password }, peer: "10.0.0.5");
        https.Headers.Host = "orvano.example.com";
        https.Headers.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(https, Cancel)).StatusCode);
    }

    // AC-10

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("wrong", null, null)]
    [InlineData("right", "https://evil.example", null)]
    [InlineData("right", null, "cross-site")]
    [InlineData("right", null, "same-site")]
    public async Task A_change_needs_the_csrf_header_and_a_same_origin(string? csrf, string? origin, string? fetchSite)
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();
        using var request = Request(HttpMethod.Delete, "/v1/account/session", session, csrf: false);
        if (csrf is not null)
        {
            request.Headers.Add(CsrfHeader, csrf == "right" ? session.Csrf : "wrong");
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
        if (origin is not null)
        {
            Assert.Contains("evil.example", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Contains("http://localhost", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
    }

    [Fact]
    public async Task Origins_are_compared_ignoring_case_and_default_ports_and_the_allowed_list_is_accepted()
    {
        var (factory, _, session) = await StartClaimedAsync(more: new Dictionary<string, string> { ["Auth:AllowedOrigins:0"] = "http://localhost:3000" });
        await using var _f = factory;
        using var client = factory.Client();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session, csrf: false), Cancel)).StatusCode);

        using var allowed = Request(HttpMethod.Post, "/v1/account/sessions", null, new { email = Email, password = Password });
        allowed.Headers.Add("Origin", "http://localhost:3000");
        allowed.Headers.Add("Sec-Fetch-Site", "same-origin");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(allowed, Cancel)).StatusCode);

        using var https = ApiTestHost.Request(HttpMethod.Post, "/v1/account/sessions", new { email = Email, password = Password }, peer: "10.0.0.5");
        https.Headers.Host = "orvano.example.com";
        https.Headers.Add("X-Forwarded-Proto", "https");
        https.Headers.Add("Origin", "HTTPS://Orvano.Example.com:443");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(https, Cancel)).StatusCode);

        using var foreign = Request(HttpMethod.Post, "/v1/account/sessions", null, new { email = Email, password = Password });
        foreign.Headers.Add("Origin", "https://evil.example");
        await ApiTestHost.ProblemAsync(await client.SendAsync(foreign, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
    }

    // AC-11, AC-12

    [Fact]
    public async Task Without_a_caller_every_secured_endpoint_answers_401_and_routing_answers_are_unchanged()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        using var client = factory.Client();

        foreach (var path in new[] { "/v1/secured/client", "/v1/secured/server", "/v1/secured/management", "/v1/account/session" })
        {
            using var response = await client.GetAsync(path, Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.required");
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }

        await ApiTestHost.ProblemAsync(await client.GetAsync("/v1/nothing_here", Cancel), HttpStatusCode.NotFound, "route.not_found");
        using (var wrongMethod = await client.PutAsJsonAsync("/v1/setup", new { }, Cancel))
        {
            await ApiTestHost.ProblemAsync(wrongMethod, HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");
            Assert.Contains("GET", wrongMethod.Content.Headers.Allow);
        }

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_session_caller_reaches_management_endpoints_only_and_a_test_caller_cannot_use_the_account_endpoints()
    {
        var (factory, _, session) = await StartClaimedAsync();
        await using var _f = factory;
        await factory.RunSetupPipelineAsync(Cancel); // spec 0011: the role marked probes need a member
        using var client = factory.Client();
        var tester = ApiTestHost.NewAccount();

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/client", session), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/server", session), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/management", session), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Post, "/v1/secured/management", session), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/contract/events", session), Cancel)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/secured/client", actor: tester), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/secured/server", actor: tester), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/account/session", actor: tester), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        using var both = Request(HttpMethod.Get, "/v1/account/session", session);
        both.Headers.Add(ApiTestHost.ActorHeader, ApiTestHost.ActorValue(tester));
        await ApiTestHost.ProblemAsync(await client.SendAsync(both, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task The_real_host_marks_exactly_its_anonymous_operations()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        Assert.Equal(
            ["account.create_session", "account.reset_password", "account.send_password_reset", "auth.get_jwks", "auth.refresh_session", "auth.reset_password", "auth.send_magic_link", "auth.send_passcode", "auth.send_password_reset", "auth.sign_in_with_id_token", "auth.sign_in_with_magic_link", "auth.sign_in_with_oauth", "auth.sign_in_with_passcode", "auth.sign_in_with_password", "auth.sign_up_with_password", "auth.start_oauth", "auth.verify_email", "cli_login.exchange", "cli_login.start", "contract.get_errors", "contract.get_events", "contract.get_openapi", "email_unsubscribe.confirm", "email_unsubscribe.get", "file.serve", "invitation.accept", "invitation.preview", "realtime.connect", "setup.claim", "setup.get_status"],
            AnonymousOperations(host));

        // A planted anonymous endpoint is caught.
        await using var planted = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
            v1.MapGet("/leak", () => "x").WithName("leak.get").WithSurface(ApiSurface.Management).AllowAnonymous()));
        Assert.Contains("leak.get", AnonymousOperations(planted));
    }

    // Review 2026-12-01, the blocker: routing matches /V1 like /v1, so every /v1 stage must too.

    [Theory]
    [InlineData("/V1/account/session")]
    [InlineData("/v1/ACCOUNT/session")]
    [InlineData("/V1/Secured/Management")]
    public async Task A_path_in_another_case_is_denied_like_v1(string path)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        using var client = factory.Client();

        using var response = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, path)), Cancel);

        await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.required");
        Assert.True(response.Headers.Contains("RateLimit-Limit"), "the rate limiter counted the request");
    }

    [Fact]
    public async Task A_session_caller_on_a_path_in_another_case_meets_the_surface_and_csrf_rules()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, "/V1/secured/client", session)), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Delete, "/V1/account/session", session, csrf: false)), Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        using var foreign = ContractCheck.Skip(Request(HttpMethod.Post, "/V1/Account/Sessions", null, new { email = Email, password = Password }));
        foreign.Headers.Add("Origin", "https://evil.example");
        await ApiTestHost.ProblemAsync(await client.SendAsync(foreign, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        using var dryRun = ContractCheck.Skip(Request(HttpMethod.Post, "/V1/account/sessions", null, new { email = Email, password = Password }));
        dryRun.Headers.Add("Orvano-Dry-Run", "true");
        using var dryAnswer = await client.SendAsync(dryRun, Cancel);
        Assert.Equal("true", (await JsonAsync(dryAnswer, HttpStatusCode.OK, Cancel)).GetProperty("dry_run").GetRawText());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
    }

    // AC-13

    [Fact]
    public async Task Sign_out_ends_the_session_and_sign_out_everywhere_ends_them_all()
    {
        var (factory, owner, first) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();
        var second = await factory.SignInAsync(Cancel);
        var third = await factory.SignInAsync(Cancel);

        using (var signOut = await client.SendAsync(Request(HttpMethod.Delete, "/v1/account/session", first), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
            Assert.StartsWith($"{CookieName}=; Path=/; Max-Age=0", SetCookie(signOut), StringComparison.Ordinal);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", first), Cancel), HttpStatusCode.Unauthorized, "auth.required");

        using (var dryRun = Request(HttpMethod.Delete, "/v1/account/sessions", second))
        {
            dryRun.Headers.Add("Orvano-Dry-Run", "true");
            using var response = await client.SendAsync(dryRun, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(SetCookie(response));
        }

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/account/sessions", second), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", third), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        Assert.Equal(
            ["{\"all\": false, \"sessions_ended\": 1}", "{\"all\": true, \"sessions_ended\": 2}"],
            await ColumnAsync(owner, "SELECT jsonb_build_object('all', payload->'all', 'sessions_ended', payload->'sessions_ended')::text FROM core.outbox_events WHERE type = 'account.signed_out' ORDER BY seq", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.signed_out'", Cancel));
    }

    // AC-14

    [Fact]
    public async Task A_rename_writes_account_updated_with_the_name_diff()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        var body = await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { name = "  Grace Admin " }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal("Grace Admin", body.GetProperty("name").GetString());
        Assert.Equal("""{"after": {"name": "Grace Admin"}, "before": {"name": "Ada Admin"}}""",
            await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'account.updated'", Cancel));
    }

    [Fact]
    public async Task A_password_change_ends_every_other_session_and_replaces_the_callers()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();
        var other = await factory.SignInAsync(Cancel);
        var otherTwo = await factory.SignInAsync(Cancel);
        const string NewPassword = "a brand new long password";

        using var response = await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = Password, new_password = NewPassword }), Cancel);
        await JsonAsync(response, HttpStatusCode.OK, Cancel);
        var replaced = CookieValue(SetCookie(response)!);

        foreach (var old in new[] { session, other, otherTwo })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", old), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        }

        var fresh = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session with { Cookie = replaced }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.NotEqual(session.Csrf, fresh.GetProperty("csrf_token").GetString());
        Assert.Equal("3", await ScalarAsync<string>(owner, "SELECT payload->>'sessions_ended' FROM core.outbox_events WHERE type = 'account.password_changed'", Cancel));
        await factory.SignInAsync(Cancel, password: NewPassword);
    }

    [Fact]
    public async Task A_wrong_current_password_is_refused_audited_and_counted_and_a_missing_one_is_a_validation_error()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        var missing = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { new_password = "a brand new long password" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("current_password", missing.GetProperty("errors")[0].GetProperty("field").GetString());

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = "not my password", new_password = "a brand new long password" }), Cancel), HttpStatusCode.Forbidden, "account.current_password_wrong");
        Assert.Equal(["account"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'account.sign_in_failed'", Cancel));
        Assert.Equal(1, await ScalarAsync<int>(owner, "SELECT failures FROM auth.sign_in_failures", Cancel));

        await ExecuteAsync(owner, "UPDATE auth.sign_in_failures SET failures = 5, locked_until = now() + interval '15 minutes'", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = Password, new_password = "a brand new long password" }), Cancel), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        Assert.DoesNotContain(Password, await ScalarAsync<string>(owner, "SELECT string_agg(coalesce(diff::text, ''), ' ') FROM core.audit_events", Cancel) ?? "", StringComparison.Ordinal);
    }

    // AC-14 (and AC-10): after a password change the old CSRF token is refused, even on the new cookie.
    [Fact]
    public async Task After_a_password_change_the_old_csrf_token_is_refused_and_the_new_one_works()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        using var change = await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = Password, new_password = "a brand new long password" }), Cancel);
        await JsonAsync(change, HttpStatusCode.OK, Cancel);
        var replaced = session with { Cookie = CookieValue(SetCookie(change)!) };
        var fresh = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", replaced), Cancel), HttpStatusCode.OK, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", replaced, new { name = "Old Csrf" }), Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
        Assert.Equal("Ada Admin", await ScalarAsync<string>(owner, "SELECT name FROM auth.accounts", Cancel));

        var renewed = replaced with { Csrf = fresh.GetProperty("csrf_token").GetString()! };
        var renamed = await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", renewed, new { name = "New Csrf" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("New Csrf", renamed.GetProperty("name").GetString());
    }

    // AC-14: account.updated holds only the name diff, account.password_changed no diff; neither holds a password.
    [Fact]
    public async Task The_update_and_password_change_audit_rows_never_hold_a_password()
    {
        var (factory, owner, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();
        const string NewPassword = "a brand new long password";

        using var both = await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { name = "Grace Admin", current_password = Password, new_password = NewPassword }), Cancel);
        var account = await JsonAsync(both, HttpStatusCode.OK, Cancel);

        Assert.Equal("Grace Admin", account.GetProperty("name").GetString());
        Assert.False(account.TryGetProperty("password", out _));
        Assert.Equal(["account.password_changed", "account.updated"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action IN ('account.updated', 'account.password_changed') ORDER BY action", Cancel));
        Assert.Equal("""{"after": {"name": "Grace Admin"}, "before": {"name": "Ada Admin"}}""", await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'account.updated'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.password_changed' AND diff IS NULL", Cancel));
        Assert.Equal("""["name"]""", await ScalarAsync<string>(owner, "SELECT payload->>'fields' FROM core.outbox_events WHERE type = 'account.updated'", Cancel));
        var rows = string.Join('\n', await ColumnAsync(owner, """
            SELECT row_to_json(a)::text FROM core.audit_events a WHERE action LIKE 'account.%'
            UNION ALL SELECT row_to_json(o)::text FROM core.outbox_events o WHERE type LIKE 'account.%'
            """, Cancel));
        foreach (var secret in new[] { Password, NewPassword, "argon2id" })
        {
            Assert.DoesNotContain(secret, rows, StringComparison.Ordinal);
        }
    }

    // Review 2026-12-01: an outage never clears a cookie; rejected cookie lookups are bounded per address.

    [Fact]
    public async Task A_cookie_is_kept_when_the_database_could_not_check_it()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (factory, _, session) = await StartClaimedAsync(owner: owner);
        await using var _f = factory;
        using var client = factory.Client();
        var database = new Npgsql.NpgsqlConnectionStringBuilder(owner).Database!;
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{database}\" ALLOW_CONNECTIONS false", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid()", Cancel, database);
        Npgsql.NpgsqlConnection.ClearAllPools();

        try
        {
            // The claim checks the cookie itself; the lookup fails, the answer is 409 from memory, and the cookie stays.
            using var claim = Request(HttpMethod.Post, "/v1/setup/claim", session, ClaimBody(), csrf: false);
            using var response = await client.SendAsync(claim, Cancel);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Null(SetCookie(response));
        }
        finally
        {
            await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{database}\" ALLOW_CONNECTIONS true", Cancel);
        }
    }

    [Fact]
    public async Task Past_sixty_rejected_cookies_a_minute_an_address_gets_no_more_lookups()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        using var client = factory.Client();
        var cleared = 0;
        for (var i = 0; i < Orvano.Infrastructure.Api.Access.RejectionLimiter.MaxRejectedPerWindow + 5; i++)
        {
            var cookie = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            using var request = ApiTestHost.Request(HttpMethod.Get, "/v1/secured/management", peer: "203.0.113.9");
            request.Headers.Add("Cookie", $"{CookieName}={cookie}");
            using var response = await client.SendAsync(request, Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.required");
            cleared += SetCookie(response) is null ? 0 : 1;
        }

        Assert.Equal(Orvano.Infrastructure.Api.Access.RejectionLimiter.MaxRejectedPerWindow, cleared);
    }

    [Fact]
    public async Task A_new_password_equal_to_the_current_one_is_refused()
    {
        var (factory, _, session) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        var problem = await ApiTestHost.ProblemAsync(
            await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = Password, new_password = Password }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal("new_password", problem.GetProperty("errors")[0].GetProperty("field").GetString());
    }

    private static List<string> AnonymousOperations(OrvanoAppFactory host) =>
    [
        .. host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => ApiPaths.IsV1("/" + (e.RoutePattern.RawText ?? "").TrimStart('/')) && e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? e.DisplayName ?? "")
            .Order(StringComparer.Ordinal),
    ];

    private static async Task<OrvanoAppFactory> Host(string owner, ManualClock? clock = null, IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null) =>
        await PipelineTestHost.Create(owner, settings: Settings(more), clock: clock, consumers: false, configure: services =>
        {
            AuthProbes.Register(services);
            configure?.Invoke(services);
        }).StartAsync(Cancel);

    private async Task<(OrvanoAppFactory Factory, string Owner, TestSession Session)> StartClaimedAsync(ManualClock? clock = null, IReadOnlyDictionary<string, string>? more = null, string? owner = null)
    {
        owner ??= await postgres.CreateDatabaseAsync();
        var factory = await Host(owner, clock, more);
        return (factory, owner, await factory.ClaimAsync(Cancel));
    }
}
