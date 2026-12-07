using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// No passwordless secret leaks (spec 0021, AC-11): with <c>Debug</c> logs, across both sends (a new email, a known
/// user, a resend inside the minute, an unknown email with <c>create_user</c> off), both sign ins, a wrong code and the
/// unproven password clear, no log, response body or platform row holds a magic link, its token, a code, a stored token
/// hash or the password, and no audit row holds an end user email.
/// </summary>
public sealed class PasswordlessLeakTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string Password = "unproven quiet harbor 41";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_link_token_code_or_hash_reaches_a_log_a_body_or_a_row()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
        }, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var known = NewEmail();
        var created = NewEmail();
        var unknown = NewEmail();
        var unproven = NewEmail();
        var bodies = new StringBuilder();
        var hashes = new List<string>();
        var rows = new StringBuilder();
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await client.SendAsync(request, Cancel);
            bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            return response;
        }

        async Task KeepHashesAsync()
        {
            hashes.AddRange(await ColumnAsync(owner, "SELECT encode(token_hash, 'hex') FROM auth.sign_in_tokens", Cancel));
            rows.AppendLine(await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM core.jobs t", Cancel));
        }

        // A magic link to a new email, its resend inside the minute, and the sign in that creates the user.
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendMagicLink(project, known))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendMagicLink(project, known))).StatusCode);
        await KeepHashesAsync();
        var link = await host.LinkToAsync(mailpit.Mailpit, known, Cancel);
        await AuthTestSupport.JsonAsync(await SendAsync(MagicLinkSignIn(project, TokenOf(link))), HttpStatusCode.Created, Cancel);

        // A code to the known user, a wrong try, then the right one.
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendPasscode(project, known))).StatusCode);
        await KeepHashesAsync();
        var knownCode = await host.CodeToAsync(mailpit.Mailpit, known, Cancel, count: 2);
        var wrong = knownCode == "731942" ? "731943" : "731942";
        await ApiTestHost.ProblemAsync(await SendAsync(PasscodeSignIn(project, known, wrong)), HttpStatusCode.BadRequest, "auth.passcode_invalid");
        await AuthTestSupport.JsonAsync(await SendAsync(PasscodeSignIn(project, known, knownCode)), HttpStatusCode.Created, Cancel);

        // A code that creates its user, and an unknown email with create_user off.
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendPasscode(project, created))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendPasscode(project, unknown, createUser: false))).StatusCode);
        await KeepHashesAsync();
        var createdCode = await host.CodeToAsync(mailpit.Mailpit, created, Cancel);
        await AuthTestSupport.JsonAsync(await SendAsync(PasscodeSignIn(project, created, createdCode)), HttpStatusCode.Created, Cancel);

        // A password set before the email was proven, cleared by a magic link (AC-9).
        await AuthTestSupport.JsonAsync(await SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = unproven, password = Password })),
            HttpStatusCode.Created, Cancel);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(SendMagicLink(project, unproven))).StatusCode);
        await KeepHashesAsync();
        var clearLink = await host.LinkToAsync(mailpit.Mailpit, unproven, Cancel);
        await AuthTestSupport.JsonAsync(await SendAsync(MagicLinkSignIn(project, TokenOf(clearLink))), HttpStatusCode.Created, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE password_hash IS NOT NULL", Cancel));

        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        foreach (var table in new[] { "core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.idempotency_keys" })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", Cancel));
        }

        var secrets = new List<string> { Password, link, clearLink, TokenOf(link), TokenOf(clearLink) };
        secrets.AddRange(hashes.Distinct(StringComparer.Ordinal));
        Assert.True(hashes.Distinct(StringComparer.Ordinal).Count() >= 4, "The hashes were read.");
        var haystacks = new Dictionary<string, string>
        {
            ["logs"] = host.Logs.AllText,
            ["bodies"] = bodies.ToString(),
            ["rows"] = rows.ToString(),
        };
        Assert.Contains("sign in email", haystacks["logs"], StringComparison.OrdinalIgnoreCase);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"The {where} hold a secret ({secret.Length} characters).");
            }

            // A code is six digits, so it is searched for standing alone; a fraction of a second (after a dot) is not a code.
            foreach (var code in new[] { knownCode, wrong, createdCode })
            {
                Assert.False(Regex.IsMatch(text, $"(?<![0-9A-Za-z.]){code}(?![0-9A-Za-z])"), $"The {where} hold a sign in code.");
            }
        }

        var audit = await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM core.audit_events t", Cancel);
        Assert.Contains("passcode.requested", audit, StringComparison.Ordinal);
        foreach (var address in new[] { known, created, unknown, unproven })
        {
            Assert.DoesNotContain(address, audit, StringComparison.OrdinalIgnoreCase);
        }
    }
}
