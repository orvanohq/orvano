using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Sends with a template or inline content and variables (spec 0056, AC-5 to AC-8).</summary>
public sealed class TemplateSendTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task CreateTemplateAsync(HttpClient client, EmailProject project, object body) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", body), Cancel), HttpStatusCode.Created, Cancel);

    // covers: AC-6, AC-8, the copy at send time, one pass rendering and the encoding per part.
    [Fact]
    public async Task A_template_send_renders_variables_once_encoded_per_part_and_keeps_its_own_copy()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Bakery");
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        await CreateTemplateAsync(client, project, new
        {
            key = "shipped",
            name = "Shipped",
            subject = "Order {{order_id}} shipped",
            text = "Hi {{email}}. Note: {{note}}. Empty: [{{empty}}].",
            html = "<p title=\"{{note}}\">Order {{order_id}}</p>",
        });

        var send = await client.SendEmailAsync(project, new
        {
            user_ids = new[] { ada },
            template = "shipped",
            variables = new { order_id = "A\u2028B\r\nC", note = "\"<b>{{email}}</b>\"", empty = "", unused = "dropped" },
        }, Cancel);
        Assert.Equal("shipped", send.GetProperty("template").GetString());
        Assert.Equal("Order {{order_id}} shipped", send.GetProperty("subject").GetString());

        // Editing the template now changes nothing about this send.
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/shipped", new { subject = "Changed" }), Cancel), HttpStatusCode.OK, Cancel);
        var stored = await ScalarAsync<string>(owner, "SELECT variables::text FROM email.sends", Cancel);
        Assert.DoesNotContain("unused", stored, StringComparison.Ordinal);

        await host.DrainEmailAsync(owner, Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal("Order A B C shipped", message.GetProperty("Subject").GetString());
        Assert.Contains($"Hi {adaEmail}. Note: \"<b>{{{{email}}}}</b>\". Empty: [].", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        var html = message.GetProperty("HTML").GetString()!;
        Assert.Contains("title=\"&quot;&lt;b&gt;{{email}}&lt;/b&gt;&quot;\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(adaEmail, html.Replace($"Hi {adaEmail}", "", StringComparison.Ordinal), StringComparison.Ordinal);

        // Deleting the template leaves the send readable.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, "/v1/templates/shipped"), Cancel)).StatusCode);
        var done = await client.GetSendAsync(project, send.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("shipped", done.GetProperty("template").GetString());
        Assert.Equal("done", done.GetProperty("status").GetString());
    }

    // covers: AC-5, AC-7, every refusal, reported together, writing nothing.
    [Fact]
    public async Task Content_and_variable_mistakes_are_refused_together_and_write_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        await CreateTemplateAsync(client, project, new { key = "news", name = "News", subject = "{{topic_name}}", text = "Leave: {{unsubscribe_url}} {{a}} {{b}}" });
        await CreateTemplateAsync(client, project, new { key = "plain", name = "Plain", subject = "Hi", text = "{{b}} {{a}}" });

        async Task<JsonElement> Refused(object body, HttpStatusCode status, string code) =>
            await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails", body), Cancel), status, code);

        await Refused(new { user_ids = new[] { ada } }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, template = "plain", subject = "Hi" }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { user_ids = new[] { ada }, template = "nothing" }, HttpStatusCode.NotFound, "email.template_not_found");
        var topicOnly = await Refused(new { user_ids = new[] { ada }, template = "news", variables = new { a = "1", b = "2" } }, HttpStatusCode.BadRequest,
            "request.validation_failed");
        Assert.Equal("template", Assert.Single(topicOnly.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());

        var missing = await Refused(new { user_ids = new[] { ada }, template = "plain" }, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(missing.GetProperty("errors").EnumerateArray());
        Assert.Equal(("variables", "missing_variable"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
        Assert.Contains("{{a}}, {{b}}", error.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A built in name, a bad name and a bad value are refused even when unused, all at once, without quoting a value.
        var bad = await Refused(new
        {
            user_ids = new[] { ada },
            subject = "Hi",
            text = "Hi",
            variables = new Dictionary<string, object> { ["email"] = "x", ["Bad"] = "x", ["n"] = 5, ["big"] = new string('v', 10_001) },
        }, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(4, bad.GetProperty("errors").GetArrayLength());
        Assert.Contains("Orvano sets {{email}} itself.", bad.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("vvvv", bad.GetRawText(), StringComparison.Ordinal);

        var nul = await Refused(new { user_ids = new[] { ada }, subject = "{{a}}", text = "Hi", variables = new { a = "x\0y" } }, HttpStatusCode.BadRequest,
            "request.validation_failed");
        Assert.Contains("variables", nul.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind LIKE 'email.%'", Cancel));
    }

    // covers: AC-7, AC-8, inline content with a custom variable and a topic template in a topic send.
    [Fact]
    public async Task Inline_content_takes_variables_and_a_topic_template_reaches_subscribers_with_the_footer()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Club");
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, graceEmail) = await client.NewUserAsync(project, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel, name: "Club news");
        await client.AddSubscriberAsync(project, "news", grace, Cancel);
        await CreateTemplateAsync(client, project, new { key = "weekly", name = "Weekly", subject = "{{topic_name}} week {{week}}", text = "Week {{week}}." });

        await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Code {{code}}", text = "Your code is {{code}}.", variables = new { code = "X1" } }, Cancel);
        await client.SendEmailAsync(project, new { topic = "news", template = "weekly", variables = new { week = "12" } }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        var code = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal("Code X1", code.GetProperty("Subject").GetString());
        var weekly = await mailpit.Mailpit.Client.SingleToAsync(graceEmail, Cancel);
        Assert.Equal("Club news week 12", weekly.GetProperty("Subject").GetString());
        Assert.Contains("You get this email because you subscribed to Club news.", weekly.GetProperty("Text").GetString(), StringComparison.Ordinal);
        var headers = await mailpit.Mailpit.Client.HeadersAsync(weekly.GetProperty("ID").GetString()!, Cancel);
        Assert.True(headers.TryGetProperty("List-Unsubscribe", out _));
    }
}
