using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Signing in with a native sheet's ID token (spec 0025, AC-1 to AC-3, AC-8).</summary>
public sealed class IdTokenSignInTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private const string IosClient = "stub-ios-client.apps.example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private TestSession? _admin;

    [Fact]
    public async Task A_new_account_creates_the_user_and_the_same_subject_signs_in_again()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var first = await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
        var second = await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);

        Assert.Equal(UserOf(first).UserId, UserOf(second).UserId);
        Assert.Equal("google", second.GetProperty("session").GetProperty("sign_in_method").GetString());
        Assert.Equal("Ada Lovelace", first.GetProperty("user").GetProperty("identities")[0].GetProperty("name").GetString());
        Assert.Equal(["google|true"], await ColumnAsync(owner,
            "SELECT (payload->>'provider') || '|' || (payload->>'new_user') FROM core.outbox_events WHERE type = 'user.identity_linked'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.created'", Cancel));
    }

    [Fact]
    public async Task Apple_takes_the_name_from_the_body_and_a_verified_email_joins_its_user()
    {
        var (host, owner, client, project, key, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var existing = await client.CreateUserIdAsync(key, project, Cancel, stub.Account.Email);
        await ExecuteAsync(owner, "UPDATE auth.users SET email_verified_at = now()", Cancel);
        var (idToken, nonce) = NativeToken(stub, "apple");

        var tokens = await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "apple", idToken, nonce, name: "  Grace\u0007 Hopper "), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal(existing, UserOf(tokens).UserId);
        Assert.Equal(["Grace Hopper"], await ColumnAsync(owner, "SELECT name FROM auth.user_identities", Cancel));
        Assert.Equal(["apple|false"], await ColumnAsync(owner,
            "SELECT (payload->>'provider') || '|' || (payload->>'new_user') FROM core.outbox_events WHERE type = 'user.identity_linked'", Cancel));
    }

    [Fact]
    public async Task A_native_client_id_is_an_accepted_audience_and_any_other_is_refused()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var (unknown, nonce) = NativeToken(stub, "google", IosClient);
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", unknown, nonce), "audience");

        await JsonAsync(await client.SendAsync(SaveGoogle(stub, _admin!, project, new { native_client_ids = new[] { IosClient } }), Cancel), HttpStatusCode.OK, Cancel);
        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel, audience: IosClient);
        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
        var (upper, upperNonce) = NativeToken(stub, "google", IosClient.ToUpperInvariant());
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", upper, upperNonce), "audience");
    }

    [Theory]
    [InlineData(StubFault.WrongSignature, "signature")]
    [InlineData(StubFault.Hs256, "signature")]
    [InlineData(StubFault.AlgNone, "signature")]
    [InlineData(StubFault.WrongIssuer, "issuer")]
    [InlineData(StubFault.WrongAudience, "audience")]
    [InlineData(StubFault.Expired, "expired")]
    [InlineData(StubFault.NoNonce, "nonce")]
    [InlineData(StubFault.WrongNonce, "nonce")]
    public async Task Each_failed_check_answers_its_name(StubFault fault, string check)
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        stub.Fault = fault;
        var (idToken, nonce) = NativeToken(stub, "google");
        stub.Fault = StubFault.None;

        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", idToken, nonce), check);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));
    }

    // A token whose JSON cannot be read, half of a surrogate pair, fails as any token nobody signed does.
    [Theory]
    [InlineData("""{"alg":"RS256","typ":"JWT","kid":"\ud800"}""", "{}")]
    [InlineData("""{"\udc00":1,"alg":"RS256"}""", "{}")]
    [InlineData("""{"alg":"RS256","typ":"JWT","kid":"a"}""", """{"sub":"\ud800","\udc00":1}""")]
    public async Task A_token_of_unreadable_json_fails_the_signature(string header, string payload)
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (_, nonce) = NativeToken(stub, "google");
        var token = string.Join('.', new[] { header, payload, "sig" }.Select(part => System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(part))));

        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", token, nonce), "signature");
    }

    [Fact]
    public async Task The_time_subject_and_nonce_checks_hold()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        // Not a JWT at all.
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", "not.a.jwt", NewNonce()), "signature");

        // The nonce sent raw to the sheet instead of its hash.
        var raw = NewNonce();
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", stub.IssueIdToken("google", stub.GoogleClientId, raw), raw), "nonce");

        // Issued two minutes in the future.
        stub.Clock = new ShiftedClock(TimeSpan.FromMinutes(2));
        var (future, futureNonce) = NativeToken(stub, "google");
        stub.Clock = TimeProvider.System;
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", future, futureNonce), "issued_at");

        // An empty subject.
        var (noSubject, noSubjectNonce) = NativeToken(stub, "google", account: stub.Account with { Subject = "" });
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", noSubject, noSubjectNonce), "subject");

        // Expired within the minute of skew still works.
        stub.Clock = new ShiftedClock(TimeSpan.FromSeconds(-30));
        var (skewed, skewedNonce) = NativeToken(stub, "google", lifetime: TimeSpan.Zero);
        stub.Clock = TimeProvider.System;
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", skewed, skewedNonce), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_token_works_once_even_in_parallel()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (idToken, nonce) = NativeToken(stub, "google");

        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel), HttpStatusCode.Created, Cancel);
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", idToken, nonce), "used");

        var (shared, sharedNonce) = NativeToken(stub, "google");
        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.SendAsync(IdTokenSignIn(project, "google", shared, sharedNonce), Cancel)));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], answers.Select(a => a.StatusCode).Order());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task A_refused_token_records_nothing_and_answers_the_same_again()
    {
        var (host, owner, client, project, _, stub) = await StartAsync(OAuthTestSupport.NewAccount(verified: false));
        await using var _h = host;
        using var _c = client;
        var (idToken, nonce) = NativeToken(stub, "google");

        for (var i = 0; i < 2; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel), HttpStatusCode.Forbidden, "auth.oauth_email_unverified");
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));

        stub.Account = OAuthTestSupport.NewAccount();
        var (fresh, freshNonce) = NativeToken(stub, "google");
        await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "google", fresh, freshNonce, createUser: false), Cancel), HttpStatusCode.Forbidden,
            "auth.oauth_no_account");
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", fresh, freshNonce), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_dry_run_runs_every_check_and_records_nothing()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (idToken, nonce) = NativeToken(stub, "google");
        using var dry = IdTokenSignIn(project, "google", idToken, nonce);
        dry.Headers.Add("Orvano-Dry-Run", "true");

        var body = await DryRunResultAsync(await client.SendAsync(dry, Cancel), 201, Cancel);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("access_token").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("refresh_token").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_bad_body_is_a_validation_error_and_is_never_counted()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (idToken, nonce) = NativeToken(stub, "google");
        const string Peer = "203.0.113.91";

        foreach (var (request, field) in new (HttpRequestMessage, string)[]
        {
            (IdTokenSignIn(project, "google", "", nonce, peer: Peer), "id_token"),
            (IdTokenSignIn(project, "google", new string('a', 8193), nonce, peer: Peer), "id_token"),
            (IdTokenSignIn(project, "google", idToken, "short", peer: Peer), "nonce"),
            (IdTokenSignIn(project, "google", idToken, new string('n', 31) + "!", peer: Peer), "nonce"),
            (IdTokenSignIn(project, "google", idToken, new string('n', 129), peer: Peer), "nonce"),
            (IdTokenSignIn(project, "google", idToken, nonce, name: new string('x', 256), peer: Peer), "name"),
            (IdTokenSignIn(project, "github", idToken, nonce, peer: Peer), "provider"),
        })
        {
            using (request)
            {
                var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
                Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
            }
        }

        // A create_user that is not a boolean.
        // Off contract on purpose: create_user is sent as a string.
        using var wrongType = ContractCheck.Skip(Anonymous(HttpMethod.Post, "/v1/auth/oauth/google/id_token", project, new { id_token = idToken, nonce, create_user = "yes" }, Peer));
        await ApiTestHost.ProblemAsync(await client.SendAsync(wrongType, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce, peer: Peer), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task Sixty_failed_tokens_lock_the_address_out()
    {
        var (host, _, client, project, _, stub) = await StartAsync(configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var _c = client;
        const string Peer = "203.0.113.92";

        for (var i = 0; i < 60; i++)
        {
            await ProblemDetailAsync(client, IdTokenSignIn(project, "google", "not.a.jwt", NewNonce(), peer: Peer), "signature");
        }

        var (idToken, nonce) = NativeToken(stub, "google");
        using var limited = await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce, peer: Peer), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    // covers: spec 0026 AC-4
    [Fact]
    public async Task Like_every_sign_in_it_counts_sign_in_per_ip_before_any_read_and_never_oauth_start_per_ip()
    {
        var (host, owner, client, project, _, stub) = await StartAsync(more: new Dictionary<string, string>
        {
            ["Auth:Limits:Enabled"] = "true",
            ["Auth:Limits:Defaults:SignInPerIp:Max"] = "2",
            ["Auth:Limits:Defaults:OAuthStartPerIp:Max"] = "1",
        });
        await using var _h = host;
        using var _c = client;
        const string Peer = "203.0.113.93";

        // A malformed body is refused before the limit and counts nothing.
        await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "google", "", NewNonce(), peer: Peer), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        for (var i = 0; i < 2; i++)
        {
            await ProblemDetailAsync(client, IdTokenSignIn(project, "google", "not.a.jwt", NewNonce(), peer: Peer), "signature");
        }

        var (idToken, nonce) = NativeToken(stub, "google");
        using (var limited = await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce, peer: Peer), Cancel))
        {
            await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.rate_limited");
            Assert.True(limited.Headers.Contains("Retry-After"));
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));

        // The same token from another address still works, and a second sign in from there passes an oauth_start_per_ip of 1.
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce, peer: "203.0.113.94"), Cancel), HttpStatusCode.Created, Cancel);
        var (second, secondNonce) = NativeToken(stub, "google");
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", second, secondNonce, peer: "203.0.113.94"), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_disabled_provider_is_answered_before_any_check()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await JsonAsync(await client.SendAsync(SaveApple(stub, _admin!, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(IdTokenSignIn(project, "apple", "not.a.jwt", NewNonce()), Cancel), HttpStatusCode.Conflict,
            "auth.oauth_provider_disabled");

    }

    [Fact]
    public async Task The_first_token_signed_with_a_rotated_key_works()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);

        stub.RotateSigningKey();

        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
    }

    [Fact]
    public async Task A_rotated_key_that_cannot_be_read_fails_the_signature_and_keeps_the_last_good_keys()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
        var (known, knownNonce) = NativeToken(stub, "google");
        stub.RotateSigningKey();
        var (rotated, rotatedNonce) = NativeToken(stub, "google");
        stub.Fault = StubFault.DiscoveryDown;

        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", rotated, rotatedNonce), "signature");
        await JsonAsync(await client.SendAsync(IdTokenSignIn(project, "google", known, knownNonce), Cancel), HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task An_unreachable_discovery_document_answers_503_with_retry_after()
    {
        var (host, owner, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (idToken, nonce) = NativeToken(stub, "google");
        stub.Fault = StubFault.DiscoveryDown;

        using var unavailable = await client.SendAsync(IdTokenSignIn(project, "google", idToken, nonce), Cancel);

        stub.Fault = StubFault.None;
        await ApiTestHost.ProblemAsync(unavailable, HttpStatusCode.ServiceUnavailable, "auth.oauth_provider_unavailable");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.used_id_tokens", Cancel));
        Assert.Equal("30", unavailable.Headers.RetryAfter!.ToString());
    }

    [Fact]
    public async Task Metrics_count_each_outcome()
    {
        var (host, _, client, project, _, stub) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.auth.id_token_sign_ins")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    lock (outcomes)
                    {
                        outcomes.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
        await ProblemDetailAsync(client, IdTokenSignIn(project, "google", "not.a.jwt", NewNonce()), "signature");

        lock (outcomes)
        {
            Assert.Contains("success", outcomes);
            Assert.Contains("invalid", outcomes);
        }
    }

    private static async Task ProblemDetailAsync(HttpClient client, HttpRequestMessage request, string check)
    {
        using (request)
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "auth.id_token_invalid");
            Assert.Equal(check, problem.GetProperty("detail").GetString());
        }
    }

    private async Task<(OrvanoAppFactory Host, string Owner, HttpClient Client, string Project, string Key, OidcStub.OidcStub Stub)> StartAsync(StubAccount? account = null,
        IReadOnlyDictionary<string, string>? more = null, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configure = null)
    {
        var stub = oidc.Reset(account);
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel, more, configure);
        _admin = admin;
        var client = host.Client();
        var (project, key) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        return (host, owner, client, project, key, stub);
    }

    private sealed class ShiftedClock(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + shift;
    }
}
