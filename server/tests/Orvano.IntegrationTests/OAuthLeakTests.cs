using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No OAuth secret leaks (spec 0022, AC-13): with <c>Debug</c> logs, across both provider saves, Google and Apple sign
/// ins, a failed callback and a wrong verifier, no log, response body or platform row holds a client secret, the Apple
/// key, a state, a provider code, a one time code, a verifier, a nonce or an ID token, and no audit row holds an email.
/// Spec 0025 (AC-8) adds native ID token sign ins: no token, nonce or token hash outside <c>auth.used_id_tokens</c>,
/// which holds only the hash.
/// </summary>
public sealed class OAuthLeakTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_secret_state_code_verifier_or_token_reaches_a_log_a_body_or_a_row()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        var bodies = new StringBuilder();
        var secrets = new List<string> { stub.GoogleClientSecret, stub.ApplePrivateKeyPem.Split('\n')[1] };
        var emails = new List<string>();
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var response = await client.SendAsync(request, Cancel);
            if (!response.IsSuccessStatusCode)
            {
                // Only problem bodies (AC-13): the start answers its own state and nonce, and a sign in its tokens.
                bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            }

            return response;
        }

        await JsonAsync(await SendAsync(SaveGoogle(stub, admin, project)), HttpStatusCode.OK, Cancel);
        await JsonAsync(await SendAsync(SaveApple(stub, admin, project)), HttpStatusCode.OK, Cancel);

        foreach (var (provider, burn) in new[] { ("google", false), ("apple", false), ("google", true) })
        {
            stub.Account = NewAccount();
            emails.Add(stub.Account.Email!);
            var pkce = Pkce.New();
            var url = (await JsonAsync(await SendAsync(Start(project, provider, pkce)), HttpStatusCode.OK, Cancel)).GetProperty("authorization_url").GetString()!;
            var query = QueryHelpers.ParseQuery(new Uri(url).Query);
            var callback = stub.Approve(url);
            secrets.AddRange([query["state"]!, query["nonce"]!, pkce.Verifier, callback.Form.GetValueOrDefault("code") ?? QueryHelpers.ParseQuery(new Uri(callback.Url).Query)["code"]!]);
            using var back = await client.CallbackAsync(callback, Cancel);
            var code = RedirectQuery(back)["orvano_token"];
            secrets.Add(code);
            if (burn)
            {
                // A wrong verifier burns this one.
                await ApiTestHost.ProblemAsync(await SendAsync(OAuthSignIn(project, code, Pkce.New().Verifier)), HttpStatusCode.BadRequest, "auth.oauth_code_invalid");
                continue;
            }

            await JsonAsync(await SendAsync(OAuthSignIn(project, code, pkce.Verifier)), HttpStatusCode.Created, Cancel);
        }

        // A callback whose ID token is refused.
        var failed = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        stub.Fault = StubFault.WrongSignature;
        using (var back = await client.CallbackAsync(failed, Cancel))
        {
            Assert.Equal("auth.oauth_failed", RedirectQuery(back)["orvano_error"]);
        }

        // Native ID tokens (spec 0025, AC-8): a sign in, the same token again, and a token for an audience not saved.
        stub.Fault = StubFault.None;
        stub.Account = NewAccount();
        emails.Add(stub.Account.Email!);
        var subject = stub.Account.Subject;
        var (idToken, idNonce) = NativeToken(stub, OidcStub.OidcStub.Google);
        var (wrong, wrongNonce) = NativeToken(stub, OidcStub.OidcStub.Google, audience: "not-saved.apps.example.com");
        var tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(idToken)));
        secrets.AddRange([idToken, idNonce, NonceHash(idNonce), tokenHash, wrong, wrongNonce, NonceHash(wrongNonce)]);
        await JsonAsync(await SendAsync(IdTokenSignIn(project, OidcStub.OidcStub.Google, idToken, idNonce)), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await SendAsync(IdTokenSignIn(project, OidcStub.OidcStub.Google, idToken, idNonce)), HttpStatusCode.BadRequest, "auth.id_token_invalid");
        await ApiTestHost.ProblemAsync(await SendAsync(IdTokenSignIn(project, OidcStub.OidcStub.Google, wrong, wrongNonce)), HttpStatusCode.BadRequest, "auth.id_token_invalid");

        // auth.used_id_tokens holds the token's hash and nothing else that names it or the person.
        var used = await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM auth.used_id_tokens t", Cancel);
        Assert.Contains(tokenHash, used, StringComparison.Ordinal);
        foreach (var value in new[] { idToken, idNonce, NonceHash(idNonce), subject, stub.Account.Email! })
        {
            Assert.DoesNotContain(value, used, StringComparison.Ordinal);
        }

        Assert.NotNull(stub.LastTokenRequest);
        var rows = new StringBuilder();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        foreach (var table in new[] { "core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.idempotency_keys", "auth.oauth_flows", "auth.oauth_providers", "auth.user_identities" })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", Cancel));
        }

        var haystacks = new Dictionary<string, string>
        {
            ["logs"] = host.Logs.AllText,
            ["bodies"] = bodies.ToString(),
            ["rows"] = rows.ToString(),
        };
        Assert.Contains("failed at the callback", haystacks["logs"], StringComparison.Ordinal);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"The {where} hold a secret ({secret.Length} characters).");
            }

            Assert.False(text.Contains("eyJ", StringComparison.Ordinal), $"The {where} hold a JWT.");
        }

        // The native sign in logs no email or subject either (spec 0025, AC-8).
        Assert.DoesNotContain(subject, haystacks["logs"], StringComparison.Ordinal);
        Assert.DoesNotContain(emails[^1], haystacks["logs"], StringComparison.OrdinalIgnoreCase);

        var audit = await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM core.audit_events t", Cancel);
        Assert.Contains("user.identity_linked", audit, StringComparison.Ordinal);
        foreach (var address in emails)
        {
            Assert.DoesNotContain(address, audit, StringComparison.OrdinalIgnoreCase);
        }
    }
}
