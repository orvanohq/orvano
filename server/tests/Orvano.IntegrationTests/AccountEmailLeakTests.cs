using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No account email secret leaks (spec 0024, AC-15): with <c>Debug</c> logs, across an invite with and without email, a
/// sent and a failed invite email, a recovery for a known and an unknown email, a reset and a bad token, no log, problem
/// body or platform row holds an invite or reset token or a link with one, and nothing but the outbox holds the email
/// an unknown account was asked for. The same run checks the meters (AC-20): <c>orvano.email.sends</c> by account email
/// kind, and <c>orvano.auth.account_password_resets</c> by outcome.
/// </summary>
public sealed partial class AccountEmailLeakTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet harbor compass 17";
    private const string BadToken = "orc_zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"l{Guid.NewGuid():N}@leak.example.com";

    [GeneratedRegex(@"(orc_[0-9a-hjkmnp-tv-z]{48})")]
    private static partial Regex ResetToken();

    [Fact]
    public async Task No_invite_or_reset_token_reaches_a_log_a_problem_body_or_a_platform_row()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "orvano.email.sends" or "orvano.auth.account_password_resets")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Email:Send:MaxAttempts"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var member = NewEmail();
        await host.JoinAsync(admin, "developer", Cancel, member);
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);

        var problems = new StringBuilder();
        var secrets = new List<string> { BadToken };
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await client.SendAsync(request, Cancel);
            if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                problems.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            }

            return response;
        }

        async Task InviteAsync(string to, bool email)
        {
            var body = await JsonAsync(await SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = to, role = "viewer", send_email = email })), HttpStatusCode.Created, Cancel);
            secrets.Add(body.GetProperty("token").GetString()!);
            secrets.Add(body.GetProperty("accept_url").GetString()!);
        }

        // An invite emailed and sent, and one not emailed.
        await InviteAsync(NewEmail(), email: true);
        await InviteAsync(NewEmail(), email: false);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        // Recovery for a known and an unknown email, then a bad token and the real reset.
        var unknown = NewEmail();
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email = member }) })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email = unknown }) })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email = member }) })).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(member, Cancel);
        var token = ResetToken().Match(message.GetProperty("Text").GetString()!).Groups[1].Value;
        Assert.NotEmpty(token);
        secrets.Add(token);

        await ProblemAsync(await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token = BadToken, password = NewPassword }) }),
            HttpStatusCode.BadRequest, "account.reset_token_invalid");
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token, password = NewPassword }) })).StatusCode);
        await ProblemAsync(await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token, password = NewPassword }) }),
            HttpStatusCode.BadRequest, "account.reset_token_invalid");

        // A failed invite email: the server closed, one attempt allowed.
        await client.SaveSmtpAsync(admin, new { port = ClosedPort() }, Cancel);
        await InviteAsync(NewEmail(), email: true);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);

        Assert.Equal(["failed", "sent", "sent"], await ColumnAsync(owner, "SELECT status FROM email.account_messages ORDER BY status", Cancel));

        var rows = new StringBuilder();
        foreach (var table in new[] { "core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.idempotency_keys", "email.account_messages", "auth.account_password_resets", "auth.invitations" })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", Cancel));
        }

        var haystacks = new Dictionary<string, string> { ["logs"] = host.Logs.AllText, ["problem bodies"] = problems.ToString(), ["rows"] = rows.ToString() };
        Assert.Contains("Sent account email", haystacks["logs"], StringComparison.Ordinal);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in secrets)
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"The {where} hold a secret: {secret[..8]}…");
            }

            Assert.False(text.Contains("/console/reset-password/#", StringComparison.Ordinal), $"The {where} hold a reset link.");
            Assert.False(text.Contains("/console/invite/#", StringComparison.Ordinal), $"The {where} hold an invite link.");
        }

        // A listener hears every host in the process: each series was measured at least once.
        foreach (var series in new[]
        {
            "orvano.email.sends kind=invitation result=sent",
            "orvano.email.sends kind=invitation result=failed",
            "orvano.email.sends kind=account_password_reset result=sent",
            "orvano.auth.account_password_resets outcome=requested",
            "orvano.auth.account_password_resets outcome=unknown_email",
            "orvano.auth.account_password_resets outcome=suppressed",
            "orvano.auth.account_password_resets outcome=reset",
            "orvano.auth.account_password_resets outcome=invalid_token",
        })
        {
            Assert.Contains(series, measured);
        }

        // The unknown email reaches no log line and no audit row.
        Assert.DoesNotContain(unknown, host.Logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events t WHERE t::text ILIKE '%' || $1 || '%'", Cancel, unknown));
    }
}
