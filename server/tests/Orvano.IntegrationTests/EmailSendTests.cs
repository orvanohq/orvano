using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Sends to users: the message, the refusals, the daily limit, dry runs and the counts (spec 0054, AC-10 to AC-13, AC-15, AC-17).</summary>
public sealed class EmailSendTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_user_send_reaches_mailpit_with_its_parts_from_and_reply_to_and_the_counts_follow()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Bakery");
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, graceEmail) = await client.NewUserAsync(project, Cancel);

        var send = await client.SendEmailAsync(project, new
        {
            user_ids = new[] { ada, grace },
            subject = "Your order from {{app_name}}",
            text = "Hi {{email}}, your bread is ready.",
            html = "<p>Hi {{email}}, your <b>bread</b> is ready.</p>",
            reply_to = "help@bakery.example.com",
        }, Cancel);
        Assert.Matches("^snd_[0-9a-hjkmnp-tv-z]{26}$", send.GetProperty("id").GetString());
        Assert.Equal("queued", send.GetProperty("status").GetString());
        Assert.Equal(2, send.GetProperty("recipients").GetProperty("estimated").GetInt32());
        var id = send.GetProperty("id").GetString()!;

        await host.DrainEmailAsync(owner, Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal("Your order from Bakery", message.GetProperty("Subject").GetString());
        Assert.Equal("Bakery", message.GetProperty("From").GetProperty("Name").GetString());
        Assert.Equal("auth@orvano.example.com", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Contains($"Hi {adaEmail}, your bread is ready.", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains("<b>bread</b>", message.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        Assert.Equal("help@bakery.example.com", Assert.Single(message.GetProperty("ReplyTo").EnumerateArray()).GetProperty("Address").GetString());
        var headers = await mailpit.Mailpit.Client.HeadersAsync(message.GetProperty("ID").GetString()!, Cancel);
        Assert.False(headers.TryGetProperty("List-Unsubscribe", out _));
        await mailpit.Mailpit.Client.SingleToAsync(graceEmail, Cancel);

        var done = await client.GetSendAsync(project, id, Cancel);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal(2, done.GetProperty("recipients").GetProperty("sent").GetInt32());
        Assert.Equal(0, done.GetProperty("recipients").GetProperty("queued").GetInt32());

        // The email list knows the send's messages apart from auth emails.
        var sent = await client.ListEmailsAsync(admin, project.Id, Cancel, $"?send_id={id}");
        Assert.Equal(2, sent.GetProperty("data").GetArrayLength());
        Assert.All(sent.GetProperty("data").EnumerateArray(), m =>
        {
            Assert.Equal("send", m.GetProperty("kind").GetString());
            Assert.Equal(id, m.GetProperty("send_id").GetString());
        });
        Assert.Equal(0, (await client.ListEmailsAsync(admin, project.Id, Cancel, "?source=auth")).GetProperty("data").GetArrayLength());
        Assert.Equal(2, (await client.ListEmailsAsync(admin, project.Id, Cancel, "?source=send")).GetProperty("data").GetArrayLength());

        // The console twin lists the same send.
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/sends", admin, project.Id), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'email_send.created'", Cancel));
    }

    [Fact]
    public async Task A_send_without_html_is_text_only_and_variables_render()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Plain");
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);

        await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Note", text = "For {{ email }} from {{app_name}}." }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal($"For {adaEmail} from Plain.", message.GetProperty("Text").GetString()!.Trim());
        Assert.Equal("", message.GetProperty("HTML").GetString());
    }

    [Fact]
    public async Task Bad_bodies_unknown_users_and_missing_smtp_are_refused_and_write_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);

        async Task<JsonElement> Refused(object body, HttpStatusCode status, string code) =>
            await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails", body), Cancel), status, code);

        await Refused(new { subject = "Hi", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, topic = "news", subject = "Hi", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada, ada }, subject = "Hi", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = Array.Empty<string>(), subject = "Hi", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, subject = "Two\nlines", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, subject = "Hi", text = "Hi", html = "a\0b" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, subject = "Hi", text = "Hi", reply_to = "nobody" }, HttpStatusCode.BadRequest, "request.validation_failed");
        var unknown = await Refused(new { user_ids = new[] { ada }, subject = "Hi {{name}}", text = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("missing_variable", unknown.GetRawText(), StringComparison.Ordinal);
        var topicOnly = await Refused(new { user_ids = new[] { ada }, subject = "Hi", text = "Leave: {{unsubscribe_url}}" }, HttpStatusCode.BadRequest,
            "request.validation_failed");
        Assert.Contains("only in a topic send", topicOnly.GetRawText(), StringComparison.Ordinal);

        var stranger = Orvano.Wire.Ids.UserId.New().ToString();
        var missing = await Refused(new { user_ids = new[] { ada, stranger }, subject = "Hi", text = "Hi" }, (HttpStatusCode)422, "email.recipient_not_found");
        Assert.Contains(stranger, missing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await Refused(new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" }, HttpStatusCode.Conflict, "email.smtp_not_configured");
        await Refused(new { topic = "news", subject = "Hi", text = "Hi" }, HttpStatusCode.Conflict, "email.smtp_not_configured");

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind LIKE 'email.%'", Cancel));
    }

    [Fact]
    public async Task The_daily_limit_counts_estimates_over_24_hours_and_names_when_room_frees_up()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Sending:DailyRecipientLimit"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (a, _) = await client.NewUserAsync(project, Cancel);
        var (b, _) = await client.NewUserAsync(project, Cancel);
        var (c, _) = await client.NewUserAsync(project, Cancel);
        var (d, _) = await client.NewUserAsync(project, Cancel);

        var tooBig = await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { user_ids = new[] { a, b, c, d }, subject = "Hi", text = "Hi" }), Cancel), HttpStatusCode.TooManyRequests, "email.send_limit_reached");
        Assert.Contains("larger than the daily limit", tooBig.GetProperty("detail").GetString(), StringComparison.Ordinal);

        await client.SendEmailAsync(project, new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi" }, Cancel);
        var full = await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { user_ids = new[] { c, d }, subject = "Hi", text = "Hi" }), Cancel), HttpStatusCode.TooManyRequests, "email.send_limit_reached");
        Assert.Contains("Room for this send frees up at", full.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await client.SendEmailAsync(project, new { user_ids = new[] { c }, subject = "Hi", text = "Hi" }, Cancel);

        // Another project has its own room.
        var other = await client.EmailProjectAsync(admin, null, Cancel, "Other");
        var (e, _) = await client.NewUserAsync(other, Cancel);
        await client.SendEmailAsync(other, new { user_ids = new[] { e }, subject = "Hi", text = "Hi" }, Cancel);

        // A send older than 24 hours no longer counts.
        await ExecuteAsync(owner, "UPDATE email.sends SET created_at = created_at - interval '25 hours', send_at = send_at - interval '25 hours' WHERE project_id = $1", Cancel,
            Orvano.Wire.Ids.ProjectId.Parse(project.Id, null).Value);
        await client.SendEmailAsync(project, new { user_ids = new[] { a, b, c }, subject = "Hi", text = "Hi" }, Cancel);
    }

    [Fact]
    public async Task A_dry_run_answers_the_send_and_queues_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);

        var request = project.Key(HttpMethod.Post, "/v1/emails", new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" });
        request.Headers.Add("Orvano-Dry-Run", "true");
        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(body.GetProperty("dry_run").GetBoolean());
        Assert.Equal("queued", body.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind LIKE 'email.%'", Cancel));
        await host.DrainEmailAsync(owner, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(adaEmail, Cancel));
    }

    // covers: AC-24, a retried send with one key makes one send, one email and the same answer.
    [Fact]
    public async Task The_same_send_twice_with_one_key_makes_one_send_and_replays_the_answer()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);

        HttpRequestMessage Send()
        {
            var request = project.Key(HttpMethod.Post, "/v1/emails", new { user_ids = new[] { ada }, subject = "Once", text = "Once" });
            request.Headers.Add("Idempotency-Key", "send-once");
            return request;
        }

        using var first = await client.SendAsync(Send(), Cancel);
        using var second = await client.SendAsync(Send(), Cancel);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(Cancel), await second.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));

        await host.DrainEmailAsync(owner, Cancel);
        Assert.Equal(1, await mailpit.Mailpit.Client.CountToAsync(adaEmail, Cancel));
    }

    [Fact]
    public async Task A_blocked_user_and_a_user_without_an_address_are_skipped()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (blocked, blockedEmail) = await client.NewUserAsync(project, Cancel);
        var nameless = await client.CreateUserIdAsync(project.Key, project.Id, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(project.Key, project.Id, blocked, new { blocked = true }, Cancel)).StatusCode);

        var send = await client.SendEmailAsync(project, new { user_ids = new[] { ada, blocked, nameless }, subject = "Hi", text = "Hi" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(blockedEmail, Cancel));
        var done = await client.GetSendAsync(project, send.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("recipients").GetProperty("sent").GetInt32());
        Assert.Equal(2, done.GetProperty("recipients").GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task A_message_that_cannot_reach_smtp_in_24_hours_fails_with_the_last_error()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var (host, owner, admin) = await StartAsync(postgres, Cancel, null, services =>
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.Replace(services,
                Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port = ClosedPort(), security = "none", from_address = "auth@orvano.example.com" }, Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        var send = await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" }, Cancel);

        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());
        var row = Assert.Single((await client.ListEmailsAsync(admin, project.Id, Cancel)).GetProperty("data").EnumerateArray());
        Assert.Equal("queued", row.GetProperty("status").GetString());
        Assert.StartsWith("Could not connect", row.GetProperty("error").GetString(), StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromHours(25));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());
        row = Assert.Single((await client.ListEmailsAsync(admin, project.Id, Cancel)).GetProperty("data").EnumerateArray());
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.StartsWith("The email could not be sent within 24 hours. The last error: Could not connect", row.GetProperty("error").GetString(), StringComparison.Ordinal);
        var done = await client.GetSendAsync(project, send.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("recipients").GetProperty("failed").GetInt32());
    }
}
