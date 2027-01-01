using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The token lookup limiter and the outage answer (spec 0016, AC-6).</summary>
public sealed class UserTokenIdentifyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sixty_failed_lookups_from_one_address_lock_it_out_but_a_good_token_with_a_cached_key_keeps_working()
    {
        // A fixed clock keeps every lookup inside one limiter window.
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 5, 12, 0, 10, TimeSpan.Zero));
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var unknownKid = AccessTokenTests.Es256(new JsonObject { ["alg"] = "ES256", ["kid"] = SigningKeyId.New().ToString(), ["typ"] = "JWT" },
            new JsonObject { ["iss"] = "orvano", ["aud"] = project, ["sub"] = user.UserId, ["sid"] = user.SessionId, ["iat"] = now, ["exp"] = now + 900 }, stranger);
        var expired = AccessTokenTests.Es256(new JsonObject { ["alg"] = "ES256", ["kid"] = SigningKeyId.New().ToString(), ["typ"] = "JWT" },
            new JsonObject { ["iss"] = "orvano", ["aud"] = project, ["sub"] = user.UserId, ["sid"] = user.SessionId, ["iat"] = now - 1000, ["exp"] = now - 100 }, stranger);

        const string Peer = "2001:db8:7:8::10";

        // The first good request reads the key and caches it.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel)).StatusCode);

        // Malformed and expired tokens never count.
        for (var i = 0; i < 70; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", "a.b.c", project, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "auth.token_invalid");
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", expired, project, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "auth.token_expired");
        }

        for (var i = 0; i < 30; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", unknownKid, project, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "auth.token_invalid");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, "orr_" + new string('2', 48), peer: Peer), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        }

        using var limited = await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", unknownKid, project, peer: "2001:db8:7:8::99"), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
        Assert.Equal("50", limited.Headers.GetValues("Retry-After").Single());

        // A good refresh token this process does not know, as after a restart, is locked out with the rest.
        host.Services.GetRequiredKeyedService<RejectionLimiter>(RejectionLimiter.UserTokens).Forget(Sha256(user.RefreshToken));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken, peer: Peer), Cancel), HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");

        // The good token's key is cached, so it skips the limiter; another /64 is untouched.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project, peer: Peer), Cancel)).StatusCode);
        var rotated = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken, peer: "2001:db8:7:9::1"), Cancel), HttpStatusCode.OK, Cancel);

        // The token it turned into was issued here, so it passes the full limiter (spec 0101, AC-1).
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Refresh(project, rotated.GetProperty("refresh_token").GetString(), peer: Peer), Cancel)).StatusCode);

        clock.Advance(TimeSpan.FromMinutes(1));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", unknownKid, project, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "auth.token_invalid");
    }

    [Fact]
    public async Task The_database_failing_during_a_token_lookup_answers_service_unavailable()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        await ExecuteAsync(postgres.SuperuserFor(owner), $"REVOKE SELECT ON auth.user_sessions FROM \"{app}\"", Cancel);

        using var response = await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel);
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.StartsWith("An access token could not be checked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_database_failing_during_a_refresh_token_lookup_answers_service_unavailable()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        await ExecuteAsync(postgres.SuperuserFor(owner), $"REVOKE EXECUTE ON FUNCTION auth.find_user_session(bytea) FROM \"{app}\"", Cancel);

        using var response = await client.SendAsync(Refresh(project, user.RefreshToken), Cancel);
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.StartsWith("A refresh token could not be checked", StringComparison.Ordinal));
    }
}

/// <summary>Which surfaces a user token reaches, and who reaches the user only operations (spec 0016, AC-4, AC-7).</summary>
public sealed class UserTokenAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_user_token_reaches_only_client_endpoints_and_a_key_never_reaches_the_user_only_ones()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        foreach (var path in new[] { "/v1/test/keys/any", "/v1/test/keys/untagged", "/v1/projects", "/v1/signing_keys", $"/v1/users/{user.UserId}" })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(WithUser(HttpMethod.Get, path, user.AccessToken, project)), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            Assert.Contains("only client endpoints", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(method, "/v1/auth/session", key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Delete, "/v1/auth/sessions", key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task Another_projects_header_is_a_mismatch_and_a_console_session_with_a_user_token_is_the_session()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/users/whoami", user.AccessToken, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // The cookie stage runs first, so the session wins and a console session may not call client endpoints.
        var both = InProject(HttpMethod.Get, "/v1/auth/session", admin, project);
        both.Headers.TryAddWithoutValidation("Authorization", $"Bearer {user.AccessToken}");
        await ApiTestHost.ProblemAsync(await client.SendAsync(both, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // Refresh is anonymous, so a credential sent with it is never read: the refresh token alone decides.
        var withKey = Refresh(project, user.RefreshToken);
        withKey.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(withKey, Cancel)).StatusCode);
    }
}

/// <summary>No token, hash or private key leaks; dry runs and retries (spec 0016, AC-2, AC-17, AC-23).</summary>
public sealed class UserSessionLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_token_hash_or_private_key_reaches_a_log_an_event_an_audit_row_the_idempotency_store_or_another_answer()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Logging:LogLevel:Npgsql"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var otherBodies = new StringBuilder();
        var tokens = new List<string>();

        async Task<string> SendAsync(HttpRequestMessage request, bool holdsTokens = false)
        {
            using (request)
            {
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var response = await client.SendAsync(request, Cancel);
                var text = await response.Content.ReadAsStringAsync(Cancel);
                if (!holdsTokens)
                {
                    otherBodies.AppendLine(text);
                }

                return text;
            }
        }

        var user = JsonDocument.Parse(await SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "leak@example.com" }))).RootElement.GetProperty("id").GetString()!;
        var started = JsonDocument.Parse(await SendAsync(WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, new { }), holdsTokens: true)).RootElement;
        var access = started.GetProperty("access_token").GetString()!;
        tokens.Add(started.GetProperty("refresh_token").GetString()!);
        var refreshed = JsonDocument.Parse(await SendAsync(Refresh(project, tokens[0]), holdsTokens: true)).RootElement;
        tokens.Add(refreshed.GetProperty("refresh_token").GetString()!);
        await SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", access, project));
        await SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", access[..^2] + "xx", project));
        await SendAsync(Refresh(project, tokens[0][..^1] + (tokens[0][^1] == '0' ? '1' : '0')));
        await SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project));
        await SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }));
        await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/auth/projects/{project}/jwks"));
        await SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", refreshed.GetProperty("access_token").GetString(), project));
        await host.Relay().RelayOnceAsync(Cancel);

        var (_, signer) = await AccessTokenTests.SignerAsync(host, owner, project);
        using (signer)
        {
            var d = Convert.ToBase64String(signer.ExportParameters(true).D!);
            var pkcs8 = Convert.ToBase64String(signer.ExportPkcs8PrivateKey());
            var rows = string.Join("\n", await ColumnAsync(superuser, """
                SELECT coalesce(payload::text, '') FROM core.outbox_events
                UNION ALL SELECT coalesce(payload::text, '') FROM core.events
                UNION ALL SELECT concat_ws(' ', actor_name, target_id, diff::text) FROM core.audit_events
                UNION ALL SELECT concat_ws(' ', key, response_headers::text, convert_from(coalesce(response_body, ''::bytea), 'UTF8')) FROM core.idempotency_keys
                """, Cancel));
            Assert.NotEmpty(rows);
            Assert.DoesNotContain("leak@example.com", string.Join("\n", await ColumnAsync(superuser, "SELECT concat_ws(' ', actor_name, diff::text) FROM core.audit_events", Cancel)), StringComparison.Ordinal);
            var texts = new List<string> { access, pkcs8[..60], d };
            foreach (var token in tokens)
            {
                var hash = Sha256(token);
                texts.AddRange([token, Convert.ToHexStringLower(hash), Convert.ToHexString(hash), Convert.ToBase64String(hash)]);
            }

            foreach (var text in texts)
            {
                Assert.DoesNotContain(text, host.Logs.AllText, StringComparison.Ordinal);
                Assert.DoesNotContain(text, rows, StringComparison.Ordinal);
                Assert.DoesNotContain(text, otherBodies.ToString(), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task A_dry_run_start_shows_no_tokens_and_leaves_no_row_and_a_retried_start_makes_no_second_session()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel);
        await client.SignedInUserAsync(key, project, Cancel);
        var sessions = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel);

        var dry = WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, new { });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var result = (await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("result");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("access_token").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("refresh_token").ValueKind);
        Assert.Equal(sessions, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        var idempotency = Guid.NewGuid().ToString();
        HttpRequestMessage Start()
        {
            var request = WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, new { });
            request.Headers.Add("Idempotency-Key", idempotency);
            return request;
        }

        await JsonAsync(await client.SendAsync(Start(), Cancel), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Start(), Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal(sessions + 1, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task Starts_refreshes_ends_rejections_and_rotations_are_counted()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.auth.user_", StringComparison.Ordinal) || instrument.Name == "orvano.auth.signing_keys.rotated")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var clock = new ManualClock(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())); // whole milliseconds: Postgres keeps microseconds
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, "orr_" + new string('3', 48)), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        clock.Advance(TimeSpan.FromSeconds(11));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_reused");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", "x.y.z", project), Cancel), HttpStatusCode.Unauthorized, "auth.token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
        clock.Advance(TimeSpan.FromMinutes(15));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.token_expired");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { revoke_previous = true }), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Contains("orvano.auth.user_sessions.started method=server", measured);
        Assert.Contains("orvano.auth.user_sessions.refreshed grace=false", measured);
        Assert.Contains("orvano.auth.user_sessions.refreshed grace=true", measured);
        Assert.Contains("orvano.auth.user_sessions.ended reason=refresh_token_reused", measured);
        Assert.Contains("orvano.auth.user_tokens.rejected reason=malformed", measured);
        Assert.Contains("orvano.auth.user_tokens.rejected reason=expired", measured);
        Assert.Contains("orvano.auth.user_tokens.rejected reason=session_ended", measured);
        Assert.Contains("orvano.auth.user_tokens.rejected reason=refresh_invalid", measured);
        Assert.Contains("orvano.auth.user_tokens.rejected reason=refresh_reused", measured);
        Assert.Contains("orvano.auth.signing_keys.rotated revoke_previous=true", measured);
    }
}
