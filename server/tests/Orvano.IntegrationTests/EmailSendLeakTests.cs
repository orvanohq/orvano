using System.Net;
using System.Text;
using static Orvano.IntegrationTests.EmailSendTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No sending secret leaks (spec 0054, AC-26): with <c>Debug</c> logs, across a project SMTP save and test, a user send,
/// a topic send with an unsubscribe and a failed message, no log, problem body or platform row holds the project SMTP
/// password, an unsubscribe token or a recipient address.
/// </summary>
public sealed class EmailSendLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Password = "Pr0ject-Smtp-Pa55word-that-must-never-leak";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_password_token_or_address_reaches_a_log_a_body_or_a_platform_row()
    {
        await using var mailpit = await MailpitContainer.StartWithAuthAsync(Password, Cancel);
        var (host, owner, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string>
            {
                ["Logging:LogLevel:Default"] = "Debug",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
                ["Email:Send:MaxAttempts"] = "1",
            },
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

        var project = await client.EmailProjectAsync(admin, null, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project.Id, new
        {
            host = "localhost",
            port = mailpit.SmtpPort,
            security = "starttls",
            username = "user",
            password = Password,
            from_address = "news@store.example.com",
        }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Post, "/v1/email/project_smtp/test", admin, project.Id))).StatusCode);

        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, graceEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(project.Key(HttpMethod.Post, "/v1/emails", new { user_ids = new[] { grace }, subject = "Hi", text = "Hi" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(project.Key(HttpMethod.Post, "/v1/emails", new { topic = "news", subject = "News", text = "News" }))).StatusCode);
        await host.DrainEmailAsync(owner, Cancel);

        var token = UnsubscribeTokenOf((await mailpit.Client.SingleToAsync(adaEmail, Cancel)).GetProperty("Text").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/email/unsubscribe?token={token}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/v1/email/unsubscribe?token={token}"))).StatusCode);
        // Flip a middle character: the last one holds two spare bits, so changing it can leave the bytes the same.
        var tampered = token[..50] + (token[50] == 'A' ? 'B' : 'A') + token[51..];
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/v1/email/unsubscribe?token={tampered}"))).StatusCode);

        // A failed message: the server closed, one attempt allowed.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project.Id, new { port = ClosedPort() }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(project.Key(HttpMethod.Post, "/v1/emails", new { user_ids = new[] { grace }, subject = "Again", text = "Hi" }))).StatusCode);
        await host.DrainEmailAsync(owner, Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        Assert.Equal(["failed", "sent", "sent"], await ColumnAsync(owner, "SELECT status FROM email.messages ORDER BY status", Cancel));

        var rows = new StringBuilder();
        // This feature's rows: Auth's own user events carry the address they were made with (spec 0016), so they stay out.
        const string Ours = "~ '^(email|topic|project_smtp)'";
        foreach (var (table, filter) in new[]
                 {
                     ("core.outbox_events", $"type {Ours}"), ("core.events", $"type {Ours}"), ("core.audit_events", $"action {Ours}"), ("core.jobs", $"kind {Ours}"),
                     ("core.idempotency_keys", "true"), ("email.project_smtp_settings", "true"), ("email.sends", "true"), ("email.topic_subscriptions", "true"),
                 })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t WHERE {filter}", Cancel));
        }

        Assert.Contains("topic_subscription.opted_out", rows.ToString(), StringComparison.Ordinal);

        var haystacks = new Dictionary<string, string> { ["logs"] = host.Logs.AllText, ["bodies"] = bodies.ToString(), ["rows"] = rows.ToString() };
        Assert.Contains("Sent", haystacks["logs"], StringComparison.Ordinal);
        foreach (var (where, text) in haystacks)
        {
            foreach (var secret in new[] { Password, token, adaEmail, graceEmail })
            {
                Assert.False(text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"The {where} hold a secret or an address.");
            }
        }
    }
}
