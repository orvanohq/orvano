using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailSendTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Topic sends and the unsubscribe link: headers, footers, the anonymous page and its refusals (spec 0054, AC-14, AC-16, AC-18, AC-19).</summary>
public sealed class UnsubscribeTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Link(HttpMethod method, string token, HttpContent? content = null) =>
        new(method, $"/v1/email/unsubscribe?token={Uri.EscapeDataString(token)}") { Content = content };

    private static FormUrlEncodedContent OneClick() => new([new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")]);

    // covers: spec 0054, AC-6 and AC-19: the link in an email works also for a topic its user can no longer see.
    [Fact]
    public async Task The_link_still_opts_out_of_a_hidden_topic_the_user_was_taken_off()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel, "Bakery");
        var topic = await client.CreateTopicAsync(project, "billing", Cancel, selfService: false);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "billing", ada, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, $"/v1/topics/billing/subscribers/{ada}"), Cancel)).StatusCode);

        var token = host.UnsubscribeTokenFor(project.Id, topic.GetProperty("id").GetString()!, ada);
        await JsonAsync(await client.SendAsync(Link(HttpMethod.Post, token, OneClick()), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal("opted_out|link", await ScalarAsync<string>(owner, "SELECT state || '|' || changed_by FROM email.topic_subscriptions", Cancel));
    }

    [Fact]
    public async Task A_topic_email_carries_the_headers_and_footer_and_one_click_opts_the_user_out()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Bakery");
        await client.CreateTopicAsync(project, "news", Cancel, name: "Bakery news");
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);

        var send = await client.SendEmailAsync(project, new
        {
            topic = "news",
            subject = "{{topic_name}} this week",
            text = "Fresh bread.",
            html = "<html><body><p>Fresh bread.</p></BODY></html>",
        }, Cancel);
        Assert.Equal(1, send.GetProperty("recipients").GetProperty("estimated").GetInt32());
        await host.DrainEmailAsync(owner, Cancel);

        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal("Bakery news this week", message.GetProperty("Subject").GetString());
        var text = message.GetProperty("Text").GetString()!;
        Assert.Contains("You get this email because you subscribed to Bakery news.", text, StringComparison.Ordinal);
        Assert.Contains($"Unsubscribe: {OrvanoAppFactory.TestPublicUrl}/console/unsubscribe/#token=", text, StringComparison.Ordinal);
        var token = UnsubscribeTokenOf(text);
        var html = message.GetProperty("HTML").GetString()!;
        Assert.True(html.IndexOf("#token=" + token, StringComparison.Ordinal) < html.IndexOf("</BODY>", StringComparison.Ordinal), "The HTML footer goes before </body>.");
        var headers = await mailpit.Mailpit.Client.HeadersAsync(message.GetProperty("ID").GetString()!, Cancel);
        var listUnsubscribe = headers.GetProperty("List-Unsubscribe")[0].GetString()!;
        Assert.Equal($"<{OrvanoAppFactory.TestPublicUrl.TrimEnd('/')}/v1/email/unsubscribe?token={token}>", listUnsubscribe);
        Assert.Equal("List-Unsubscribe=One-Click", headers.GetProperty("List-Unsubscribe-Post")[0].GetString());
        Assert.StartsWith("<news.", headers.GetProperty("List-Id")[0].GetString(), StringComparison.Ordinal);

        // A GET changes nothing.
        var page = await JsonAsync(await client.SendAsync(Link(HttpMethod.Get, token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Bakery", page.GetProperty("project_name").GetString());
        Assert.Equal("Bakery news", page.GetProperty("topic_name").GetString());
        Assert.True(page.GetProperty("subscribed").GetBoolean());
        await JsonAsync(await client.SendAsync(Link(HttpMethod.Get, token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'topic_subscription.opted_out'", Cancel));

        // A dry run answers without writing; the one click POST opts out once.
        var dry = Link(HttpMethod.Post, token, OneClick());
        dry.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(dry, Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'topic_subscription.opted_out'", Cancel));
        var done = await JsonAsync(await client.SendAsync(Link(HttpMethod.Post, token, OneClick()), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(done.GetProperty("subscribed").GetBoolean());
        await JsonAsync(await client.SendAsync(Link(HttpMethod.Post, token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'topic_subscription.opted_out'", Cancel));
        Assert.Equal($"user:{ada}", await ScalarAsync<string>(owner,
            "SELECT actor_type || ':' || core.typeid('usr', actor_id) FROM core.audit_events WHERE action = 'topic_subscription.opted_out'", Cancel));
        Assert.Equal("link", await ScalarAsync<string>(owner, "SELECT changed_by FROM email.topic_subscriptions", Cancel));

        // The server cannot undo it, and the next topic send skips the user before fan out.
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics/news/subscribers", new { user_id = ada }), Cancel),
            HttpStatusCode.Conflict, "email.subscriber_opted_out");
        var next = await client.SendEmailAsync(project, new { topic = "news", subject = "Again", text = "Hi" }, Cancel);
        Assert.Equal(0, next.GetProperty("recipients").GetProperty("estimated").GetInt32());
        // Spec 0056 (AC-11): an empty send gets its fan out job too, which dispatches it and finds nobody.
        await host.DrainEmailAsync(owner, Cancel);
        Assert.Equal("done", (await client.GetSendAsync(project, next.GetProperty("id").GetString()!, Cancel)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_senders_own_unsubscribe_link_keeps_the_footer_out()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);

        await client.SendEmailAsync(project, new { topic = "news", subject = "Hi", text = "Leave here: {{ unsubscribe_url }}", html = "<p>Hi</p>" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        var text = message.GetProperty("Text").GetString()!;
        Assert.DoesNotContain("You get this email because", text, StringComparison.Ordinal);
        Assert.StartsWith("Leave here: ", text.Trim(), StringComparison.Ordinal);
        UnsubscribeTokenOf(text);

        // The HTML part had no link of its own, so it gets the footer.
        Assert.Contains("You get this email because you subscribed to", message.GetProperty("HTML").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tampered_truncated_and_gone_links_are_refused_the_same_way()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        var news = await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        var (grace, _) = await client.NewUserAsync(project, Cancel);
        var topic = news.GetProperty("id").GetString()!;
        var token = host.UnsubscribeTokenFor(project.Id, topic, ada);

        // A middle character, so the change always reaches the bytes (the last one holds two spare bits).
        var flipped = token[..50] + (token[50] == 'A' ? 'B' : 'A') + token[51..];
        var other = host.UnsubscribeTokenFor(Orvano.Wire.Ids.ProjectId.New().ToString(), topic, ada);
        foreach (var bad in new[] { flipped, token[..^2], token + "A", token[..^1] + "=", new string('!', token.Length), "", "not a token", other })
        {
            await ProblemAsync(await client.SendAsync(Link(HttpMethod.Get, bad), Cancel), HttpStatusCode.NotFound, "email.unsubscribe_link_invalid");
            await ProblemAsync(await client.SendAsync(Link(HttpMethod.Post, bad), Cancel), HttpStatusCode.NotFound, "email.unsubscribe_link_invalid");
        }

        // A user with no row can still say no; then the user is deleted and the link stops working.
        var graceToken = host.UnsubscribeTokenFor(project.Id, topic, grace);
        Assert.False((await JsonAsync(await client.SendAsync(Link(HttpMethod.Get, graceToken), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("subscribed").GetBoolean());
        await JsonAsync(await client.SendAsync(Link(HttpMethod.Post, graceToken), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("opted_out", await ScalarAsync<string>(owner, "SELECT state FROM email.topic_subscriptions", Cancel));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, $"/v1/users/{grace}"), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Link(HttpMethod.Get, graceToken), Cancel), HttpStatusCode.NotFound, "email.unsubscribe_link_invalid");

        // A gone topic.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, "/v1/topics/news"), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Link(HttpMethod.Post, token), Cancel), HttpStatusCode.NotFound, "email.unsubscribe_link_invalid");
    }

    [Fact]
    public async Task An_opt_out_and_a_deleted_topic_after_fan_out_end_messages_skipped()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        await client.CreateTopicAsync(project, "deals", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (grace, graceEmail) = await client.NewUserAsync(project, Cancel);
        var (late, lateEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.AddSubscriberAsync(project, "news", grace, Cancel);
        await client.AddSubscriberAsync(project, "deals", ada, Cancel);

        var news = await client.SendEmailAsync(project, new { topic = "news", subject = "News", text = "Hi" }, Cancel);
        var deals = await client.SendEmailAsync(project, new { topic = "deals", subject = "Deals", text = "Hi" }, Cancel);

        // A user subscribed after the send was made is not in its snapshot.
        await client.AddSubscriberAsync(project, "news", late, Cancel);

        // Fan out only: the message jobs are not due yet.
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() + interval '1 hour' WHERE kind = 'email.send_message'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() + interval '1 hour' WHERE kind = 'email.send_message'", Cancel);
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages WHERE kind = 'send'", Cancel));

        // Grace leaves news and deals is deleted; then the messages run.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, $"/v1/topics/news/subscribers/{grace}"), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, "/v1/topics/deals"), Cancel)).StatusCode);
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() WHERE kind = 'email.send_message'", Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(graceEmail, Cancel));
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(lateEmail, Cancel));
        var newsDone = await client.GetSendAsync(project, news.GetProperty("id").GetString()!, Cancel);
        Assert.Equal(1, newsDone.GetProperty("recipients").GetProperty("sent").GetInt32());
        Assert.Equal(1, newsDone.GetProperty("recipients").GetProperty("skipped").GetInt32());
        var dealsDone = await client.GetSendAsync(project, deals.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("done", dealsDone.GetProperty("status").GetString());
        Assert.Equal(1, dealsDone.GetProperty("recipients").GetProperty("skipped").GetInt32());

        var errors = (await client.ListEmailsAsync(admin, project.Id, Cancel, "?status=skipped")).GetProperty("data").EnumerateArray()
            .Select(m => m.GetProperty("error").GetString()).Order().ToList();
        Assert.Equal(["The topic was deleted before it was sent.", "The user unsubscribed before it was sent."], errors);
    }
}
