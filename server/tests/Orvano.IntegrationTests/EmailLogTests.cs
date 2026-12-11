using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The delivery log (spec 0056, AC-14 to AC-16): the user filter, one send's messages, and the redacted SMTP error.</summary>
public sealed class EmailLogTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-14
    [Fact]
    public async Task The_email_list_filters_by_user()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, _) = await client.NewUserAsync(project, Cancel);
        await client.SendEmailAsync(project, new { user_ids = new[] { ada, grace }, subject = "Hi", text = "Hi" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        var only = await client.ListEmailsAsync(admin, project.Id, Cancel, $"?user_id={ada}");
        var row = Assert.Single(only.GetProperty("data").EnumerateArray());
        Assert.Equal(adaEmail, row.GetProperty("to").GetString());
        Assert.Equal("sent", row.GetProperty("status").GetString());
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/messages?user_id=ada", admin, project.Id), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
    }

    // covers: AC-16, an SMTP error naming the recipient is stored, listed and logged without the address.
    [Fact]
    public async Task An_smtp_error_that_names_the_recipient_is_kept_without_the_address()
    {
        using var server = new RefusingSmtpServer();
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port = server.Port, security = "none", from_address = "auth@orvano.example.com" }, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var send = await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        var messages = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{send.GetProperty("id").GetString()}/messages"), Cancel),
            HttpStatusCode.OK, Cancel);
        var item = Assert.Single(messages.GetProperty("data").EnumerateArray());
        Assert.Equal("failed", item.GetProperty("status").GetString());
        var error = item.GetProperty("error").GetString()!;
        Assert.Contains("<recipient>", error, StringComparison.Ordinal);
        var local = adaEmail[..adaEmail.IndexOf('@', StringComparison.Ordinal)];
        foreach (var text in new[] { error, messages.GetRawText(), host.Logs.AllText })
        {
            Assert.DoesNotContain(local, text, StringComparison.OrdinalIgnoreCase);
        }

        var listed = await client.ListEmailsAsync(admin, project.Id, Cancel, $"?user_id={ada}");
        Assert.Equal(error, Assert.Single(listed.GetProperty("data").EnumerateArray()).GetProperty("error").GetString());
    }
}
