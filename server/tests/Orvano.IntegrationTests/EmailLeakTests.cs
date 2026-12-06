using System.Net;
using System.Text;
using Orvano.Contracts;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No email secret leaks (spec 0017, AC-17): with <c>Debug</c> logs, across a settings save, a test send, a failed test
/// send, and auth emails sent and failed, no log, problem body or pipeline row holds the SMTP password, a link or a code.
/// </summary>
public sealed class EmailLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Password = "Smtp-Pa55word-that-must-never-leak";
    private const string WrongPassword = "Wr0ng-Pa55word-that-must-never-leak";
    private const string LinkToken = "link-token-that-must-never-leak";
    private const string SentCode = "Q7X2KD9W";
    private const string FailedCode = "Z3M8RT5P";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_password_link_or_code_reaches_a_log_a_body_or_a_platform_row()
    {
        await using var mailpit = await MailpitContainer.StartWithAuthAsync(Password, Cancel);
        var (host, owner, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Email:Send:MaxAttempts"] = "1" },
            TrustAnyCertificate);
        await using var _h = host;
        using var client = host.Client();
        var bodies = new StringBuilder();
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var response = await client.SendAsync(request, Cancel);
            bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
            return response;
        }

        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        object Settings(string password, int? port = null) => new
        {
            host = "localhost",
            port = port ?? mailpit.SmtpPort,
            security = "starttls",
            username = "user",
            password,
            from_address = "auth@orvano.example.com",
        };

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, Settings(WrongPassword)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await SendAsync(Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to = "ada@example.com" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, Settings(Password)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to = "ada@example.com" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Post, "/v1/email/auth_templates/passcode/test", admin, project))).StatusCode);

        var expires = DateTimeOffset.UtcNow.AddHours(1);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "grace@users.example.com", $"https://app.example.com/in?token={LinkToken}", expires), Cancel);
        await host.QueueAuthEmailAsync(CodeEmail(project, "ada@users.example.com", SentCode, expires), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        // A failed one: the server closed, one attempt allowed.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new { port = ClosedPort() }))).StatusCode);
        await host.QueueAuthEmailAsync(CodeEmail(project, "linus@users.example.com", FailedCode, expires), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);

        var statuses = await ColumnAsync(owner, "SELECT status FROM email.messages ORDER BY status", Cancel);
        Assert.Equal(["failed", "sent", "sent"], statuses);

        var rows = new StringBuilder();
        foreach (var table in new[] { "core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.idempotency_keys", "email.messages", "email.smtp_settings" })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", Cancel));
        }

        var haystacks = new Dictionary<string, string> { ["logs"] = host.Logs.AllText, ["bodies"] = bodies.ToString(), ["rows"] = rows.ToString() };
        Assert.Contains("Sent auth email", haystacks["logs"], StringComparison.Ordinal);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in new[] { Password, WrongPassword, LinkToken, SentCode, FailedCode })
            {
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"The {where} hold a secret.");
            }
        }
    }
}
