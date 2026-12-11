using System.Net;
using System.Text;
using static Orvano.IntegrationTests.EmailSendTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No template or scheduling secret leaks (spec 0056, AC-19): with <c>Debug</c> logs, across a template create, edit and
/// test, a scheduled template send with variables that is canceled, a topic send, a send whose message fails with an SMTP
/// error naming the recipient, and one canceled at dispatch, no log, problem body or platform row holds a recipient
/// address, an unsubscribe token, the SMTP password or a variable value, and no event or audit row holds a body.
/// </summary>
public sealed class EmailTemplateLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Password = "Templ4te-Smtp-Pa55word-that-must-never-leak";
    private const string TestValue = "VALUE-of-the-test-send-7731";
    private const string SendValue = "VALUE-of-the-scheduled-send-9052";
    private const string TopicValue = "VALUE-of-the-topic-send-4418";
    private const string BodyMark = "BODYMARK-only-in-the-template-2210";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_address_token_password_value_or_body_reaches_a_log_a_body_or_a_platform_row()
    {
        await using var mailpit = await MailpitContainer.StartWithAuthAsync(Password, Cancel);
        using var refusing = new RefusingSmtpServer();
        var (host, owner, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string>
            {
                ["Logging:LogLevel:Default"] = "Debug",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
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

        // A template: create, edit, test with a value.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(InProject(HttpMethod.Post, "/v1/email/templates", admin, project.Id, new
        {
            key = "note",
            name = "Note",
            subject = "A note {{code}}",
            text = $"{BodyMark} {{{{code}}}} {{{{unsubscribe_url}}}}",
        }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Patch, "/v1/email/templates/note", admin, project.Id,
            new { html = $"<p>{BodyMark} {{{{code}}}}</p>" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/note/test", admin, project.Id,
            new { variables = new { code = TestValue } }))).StatusCode);

        // A scheduled template send with a value, canceled.
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, graceEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        var scheduled = await SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { topic = "news", template = "note", variables = new { code = SendValue }, send_at = DateTimeOffset.UtcNow.AddHours(1) }));
        Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
        var scheduledId = (await AuthTestSupport.JsonAsync(scheduled, HttpStatusCode.Created, Cancel)).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(project.Key(HttpMethod.Post, $"/v1/emails/{scheduledId}/cancel"))).StatusCode);

        // A topic send that goes out, for its unsubscribe token.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { topic = "news", template = "note", variables = new { code = TopicValue } }))).StatusCode);
        await host.DrainEmailAsync(owner, Cancel);
        var token = UnsubscribeTokenOf((await mailpit.Client.SingleToAsync(adaEmail, Cancel)).GetProperty("Text").GetString()!);

        // A message the server refuses, naming the recipient.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project.Id,
            new { host = "127.0.0.1", port = refusing.Port, security = "none", username = (string?)null, password = (string?)null }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(project.Key(HttpMethod.Post, "/v1/emails", new { user_ids = new[] { grace }, subject = "Hi", text = "Hi" })))
            .StatusCode);
        await host.DrainEmailAsync(owner, Cancel);

        // A send canceled at dispatch: its key is revoked before the job runs.
        var (second, secret) = await client.CreateKeyAsync(admin, project.Id, Cancel, Scopes);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(WithKey(HttpMethod.Post, "/v1/emails", secret, project.Id,
            new { user_ids = new[] { grace }, subject = "Hi", text = "Hi" }))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{second.GetProperty("id").GetString()}", admin, project.Id)))
            .StatusCode);
        await host.DrainEmailAsync(owner, Cancel);
        await host.Relay().RelayOnceAsync(Cancel);

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends WHERE canceled_at IS NOT NULL", Cancel));
        Assert.Equal("failed", await ScalarAsync<string>(owner, "SELECT status FROM email.messages WHERE to_address = $1", Cancel, graceEmail));

        var rows = new StringBuilder();
        const string Ours = "~ '^(email|topic|project_smtp)'";
        foreach (var (table, filter) in new[]
                 {
                     ("core.outbox_events", $"type {Ours}"), ("core.events", $"type {Ours}"), ("core.audit_events", $"action {Ours}"), ("core.jobs", $"kind {Ours}"),
                     ("core.idempotency_keys", "true"),
                 })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t WHERE {filter}", Cancel));
        }

        Assert.Contains("email_send.canceled", rows.ToString(), StringComparison.Ordinal);
        Assert.Contains("email_template.updated", rows.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(BodyMark, rows.ToString(), StringComparison.Ordinal);

        var haystacks = new Dictionary<string, string> { ["logs"] = host.Logs.AllText, ["bodies"] = bodies.ToString(), ["rows"] = rows.ToString() };
        foreach (var (where, text) in haystacks)
        {
            foreach (var secretText in new[] { Password, token, adaEmail, graceEmail, TestValue, SendValue, TopicValue })
            {
                Assert.False(text.Contains(secretText, StringComparison.OrdinalIgnoreCase), $"The {where} hold a secret, an address or a value.");
            }
        }
    }
}
