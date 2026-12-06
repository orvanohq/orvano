using System.Net;
using System.Net.Sockets;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// "Send test email" through the saved settings, against real Mailpit containers (spec 0017, AC-3, AC-4, AC-18): it
/// arrives, or the answer is the SMTP server's own error.
/// </summary>
public sealed class SmtpTestSendTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_test_email_arrives_from_the_saved_sender_with_a_text_and_an_html_part()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"{Guid.NewGuid():N}@example.com";

        var body = await JsonAsync(await client.TestSmtpAsync(admin, to, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(to, body.GetProperty("to").GetString());
        Assert.True(body.GetProperty("sent_at").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
        var message = await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
        Assert.Equal("Orvano test email", message.GetProperty("Subject").GetString());
        Assert.Equal("Orvano", message.GetProperty("From").GetProperty("Name").GetString());
        Assert.Equal("auth@orvano.example.com", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Contains("If you can read it", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains("If you can read it", message.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        var raw = await mailpit.Mailpit.Client.RawAsync(message.GetProperty("ID").GetString()!, Cancel);
        Assert.Contains("multipart/alternative", raw, StringComparison.Ordinal);
        Assert.True(raw.IndexOf("text/plain", StringComparison.Ordinal) < raw.IndexOf("text/html", StringComparison.Ordinal));
        Assert.Contains("Auto-Submitted: auto-generated", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_sender_name_the_email_is_from_the_address_alone()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit, fromName: null), Cancel);
        var to = $"{Guid.NewGuid():N}@example.com";

        await JsonAsync(await client.TestSmtpAsync(admin, to, Cancel), HttpStatusCode.OK, Cancel);

        var message = await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
        Assert.Equal("", message.GetProperty("From").GetProperty("Name").GetString());
    }

    [Fact]
    public async Task With_no_settings_the_test_answers_not_configured_and_a_bad_address_is_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.Conflict, "email.smtp_not_configured");
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        await ProblemAsync(await client.TestSmtpAsync(admin, "not an address", Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task A_closed_port_answers_send_failed_naming_the_host_and_port()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var port = ClosedPort();
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port, security = "none", from_address = "auth@orvano.example.com" }, Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.Contains($"127.0.0.1:{port}", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("check the host", problem.GetProperty("hint").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_wrong_password_answers_the_servers_refusal_without_the_password()
    {
        await using var secured = await MailpitContainer.StartWithAuthAsync("right-password", Cancel);
        var (host, _, admin) = await StartAsync(postgres, Cancel, configure: TrustAnyCertificate);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new
        {
            host = "localhost",
            port = secured.SmtpPort,
            security = "starttls",
            username = "user",
            password = "wrong-password",
            from_address = "auth@orvano.example.com",
        }, Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        var detail = problem.GetProperty("detail").GetString()!;
        Assert.True(detail.Contains("535", StringComparison.Ordinal), detail);
        Assert.DoesNotContain("wrong-password", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains("wrong-password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_right_password_over_starttls_delivers()
    {
        await using var secured = await MailpitContainer.StartWithAuthAsync("right-password", Cancel);
        var (host, _, admin) = await StartAsync(postgres, Cancel, configure: TrustAnyCertificate);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new
        {
            host = "localhost",
            port = secured.SmtpPort,
            security = "starttls",
            username = "user",
            password = "right-password",
            from_address = "auth@orvano.example.com",
        }, Cancel);

        await JsonAsync(await client.TestSmtpAsync(admin, "someone@example.com", Cancel), HttpStatusCode.OK, Cancel);

        await secured.Client.SingleToAsync("someone@example.com", Cancel);
    }

    [Fact]
    public async Task An_untrusted_certificate_is_refused()
    {
        await using var secured = await MailpitContainer.StartWithAuthAsync("right-password", Cancel);
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new
        {
            host = "localhost",
            port = secured.SmtpPort,
            security = "starttls",
            username = "user",
            password = "right-password",
            from_address = "auth@orvano.example.com",
        }, Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.Contains("TLS handshake", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, await secured.Client.CountToAsync("x@example.com", Cancel));
    }

    [Fact]
    public async Task Starttls_against_a_server_that_does_not_offer_it_says_so()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new { host = mailpit.Mailpit.Host, port = mailpit.Mailpit.SmtpPort, security = "starttls", from_address = "auth@orvano.example.com" }, Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.Contains("does not offer STARTTLS", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_recipient_answers_the_550()
    {
        await using var picky = await MailpitContainer.StartAsync(new Dictionary<string, string> { ["MP_SMTP_ALLOWED_RECIPIENTS"] = @"@allowed\.example\.com$" }, Cancel);
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(picky), Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "someone@refused.example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.StartsWith("550", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_that_never_answers_times_out()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var accepted = new List<TcpClient>();
        var accepting = Task.Run(async () =>
        {
            while (!Cancel.IsCancellationRequested)
            {
                accepted.Add(await silent.AcceptTcpClientAsync(Cancel));
            }
        }, Cancel);
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Smtp:Timeout"] = "00:00:05" });
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port, security = "none", from_address = "auth@orvano.example.com" }, Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.Equal($"Timed out at 127.0.0.1:{port} while connecting.", problem.GetProperty("detail").GetString());
        foreach (var socket in accepted)
        {
            socket.Dispose();
        }
    }

    [Fact]
    public async Task A_password_that_no_longer_opens_asks_for_it_again()
    {
        await using var secured = await MailpitContainer.StartWithAuthAsync("right-password", Cancel);
        var (host, owner, admin) = await StartAsync(postgres, Cancel, configure: TrustAnyCertificate);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new
        {
            host = "localhost",
            port = secured.SmtpPort,
            security = "starttls",
            username = "user",
            password = "right-password",
            from_address = "auth@orvano.example.com",
        }, Cancel);
        await ScalarAsync<int>(owner, "UPDATE email.smtp_settings SET password = set_byte(password, length(password) - 1, get_byte(password, length(password) - 1) # 1) RETURNING 1", Cancel);

        var problem = await ProblemAsync(await client.TestSmtpAsync(admin, "x@example.com", Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        Assert.Equal("The saved SMTP password can no longer be read. Save it again.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_dry_run_sends_nothing_and_a_replayed_key_sends_once()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"{Guid.NewGuid():N}@example.com";

        var dry = Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var dryBody = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(to, dryBody.GetProperty("result").GetProperty("to").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, dryBody.GetProperty("result").GetProperty("sent_at").ValueKind);
        await Task.Delay(300, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));

        var key = Guid.NewGuid().ToString();
        for (var i = 0; i < 2; i++)
        {
            var request = Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to });
            request.Headers.Add("Idempotency-Key", key);
            var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(i == 1, response.Headers.Contains("Idempotency-Replayed"));
        }

        await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
    }

    [Fact]
    public async Task A_key_reused_after_a_failure_sends_again()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port = ClosedPort(), security = "none", from_address = "auth@orvano.example.com" }, Cancel);
        var key = Guid.NewGuid().ToString();
        var to = $"{Guid.NewGuid():N}@example.com";

        var failing = Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to });
        failing.Headers.Add("Idempotency-Key", key);
        await ProblemAsync(await client.SendAsync(failing, Cancel), HttpStatusCode.BadGateway, "email.send_failed");

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var retry = Request(HttpMethod.Post, "/v1/email/smtp/test", admin, new { to });
        retry.Headers.Add("Idempotency-Key", key);
        await JsonAsync(await client.SendAsync(retry, Cancel), HttpStatusCode.OK, Cancel);
        await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
