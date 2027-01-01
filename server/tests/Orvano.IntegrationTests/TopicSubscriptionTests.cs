using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Topics and consent: the twins, the key rules, each subscription change from each caller (spec 0054, AC-1 to AC-9, AC-13, AC-25).</summary>
public sealed class TopicSubscriptionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<long> CountAsync(string owner, string action) =>
        await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = $1", Cancel, action);

    [Fact]
    public async Task Topics_are_made_read_changed_and_deleted_on_both_twins()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);

        var news = await client.CreateTopicAsync(project, "news", Cancel);
        Assert.Matches("^tpc_[0-9a-hjkmnp-tv-z]{26}$", news.GetProperty("id").GetString());
        Assert.Equal("The news", news.GetProperty("name").GetString());
        Assert.True(news.GetProperty("self_service").GetBoolean());
        Assert.Equal(0, news.GetProperty("subscriber_count").GetInt32());
        var console = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/topics", admin, project.Id, new { key = "billing", name = "Billing" }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.Equal(JsonValueKind.Null, console.GetProperty("description").ValueKind);

        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics", new { key = "news", name = "Again" }), Cancel), HttpStatusCode.Conflict, "email.topic_exists");
        foreach (var bad in new object[] { new { key = "News", name = "x" }, new { key = "-news", name = "x" }, new { key = "news", name = "" }, new { key = "n2", name = "a\u0007b" },
                     new { key = "n3", name = "ok", description = new string('d', 501) } })
        {
            await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics", bad), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/topics", admin, project.Id), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["billing", "news"], list.GetProperty("data").EnumerateArray().Select(t => t.GetProperty("key").GetString()!));
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/nothing"), Cancel), HttpStatusCode.NotFound, "email.topic_not_found");

        // An empty change is refused; one that changes nothing writes nothing; a change writes its event.
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/topics/news", new { }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/topics/news", new { name = "The news" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await CountAsync(owner, "email_topic.updated"));
        var changed = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/topics/news", new { description = (string?)null, self_service = false }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("description").ValueKind);
        Assert.False(changed.GetProperty("self_service").GetBoolean());
        Assert.Equal(1L, await CountAsync(owner, "email_topic.updated"));

        // A delete forgets every row, opt outs included: a new topic with the key starts empty.
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/email/topics/news", admin, project.Id), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.topic_subscriptions", Cancel));
        await client.CreateTopicAsync(project, "news", Cancel);
        Assert.Equal(0, (await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/news/subscribers"), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").GetArrayLength());
        Assert.Equal(2L, await CountAsync(owner, "email_topic.created") - 1);
        Assert.Equal(1L, await CountAsync(owner, "email_topic.deleted"));
    }

    [Fact]
    public async Task The_topic_cap_holds_under_concurrent_creates()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Topics:MaxPerProject"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);

        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i += 2)
        {
            // Two creates at once, three rounds: exactly three topics fit.
            var pair = await Task.WhenAll(
                client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics", new { key = $"t{i}", name = "T" }), Cancel),
                client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics", new { key = $"t{i + 1}", name = "T" }), Cancel));
            answers.AddRange(pair.Select(r => r.StatusCode));
        }

        Assert.Equal(3, answers.Count(a => a == HttpStatusCode.Created));
        Assert.Equal(3, answers.Count(a => a == HttpStatusCode.Conflict));
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics", new { key = "more", name = "T" }), Cancel), HttpStatusCode.Conflict, "email.topic_limit_reached");
    }

    [Fact]
    public async Task A_user_manages_their_own_subscriptions_and_an_opt_out_sticks()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        await client.CreateTopicAsync(project, "billing", Cancel, selfService: false);
        var user = await client.SignedInUserAsync(project.Key, project.Id, Cancel, EmailLinkTestSupport.NewEmail());
        HttpRequestMessage AsUser(HttpMethod method, string path, object? json = null) => WithUser(method, path, user.AccessToken, project.Id, json);

        // Only self service topics show until the user has a row.
        var mine = await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Get, "/v1/email/subscriptions"), Cancel), HttpStatusCode.OK, Cancel);
        var item = Assert.Single(mine.GetProperty("data").EnumerateArray());
        Assert.Equal("news", item.GetProperty("topic").GetString());
        Assert.False(item.GetProperty("subscribed").GetBoolean());

        var subscribed = await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "news" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(subscribed.GetProperty("subscribed").GetBoolean());
        await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "news" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await CountAsync(owner, "topic_subscription.subscribed"));
        await ProblemAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "billing" }), Cancel), HttpStatusCode.NotFound, "email.topic_not_found");
        await ProblemAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "nothing" }), Cancel), HttpStatusCode.NotFound, "email.topic_not_found");

        // A topic the user cannot see answers as one that does not exist, and leaves no row behind.
        await ProblemAsync(await client.SendAsync(AsUser(HttpMethod.Delete, "/v1/email/subscriptions/billing"), Cancel), HttpStatusCode.NotFound, "email.topic_not_found");
        mine = await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Get, "/v1/email/subscriptions"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("news", Assert.Single(mine.GetProperty("data").EnumerateArray()).GetProperty("topic").GetString());

        // The server puts the user on billing; the user can see it and leave it.
        await client.AddSubscriberAsync(project, "billing", user.UserId, Cancel);
        mine = await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Get, "/v1/email/subscriptions"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["billing", "news"], mine.GetProperty("data").EnumerateArray().Select(t => t.GetProperty("topic").GetString()!));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsUser(HttpMethod.Delete, "/v1/email/subscriptions/billing"), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsUser(HttpMethod.Delete, "/v1/email/subscriptions/billing"), Cancel)).StatusCode);
        Assert.Equal(1L, await CountAsync(owner, "topic_subscription.opted_out"));
        await ProblemAsync(await client.SendAsync(AsUser(HttpMethod.Delete, "/v1/email/subscriptions/nothing"), Cancel), HttpStatusCode.NotFound, "email.topic_not_found");

        // The opt out stands against the server: add refuses and remove keeps the row.
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics/billing/subscribers", new { user_id = user.UserId }), Cancel),
            HttpStatusCode.Conflict, "email.subscriber_opted_out");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, $"/v1/topics/billing/subscribers/{user.UserId}"), Cancel)).StatusCode);
        var rows = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/billing/subscribers"), Cancel), HttpStatusCode.OK, Cancel);
        var row = Assert.Single(rows.GetProperty("data").EnumerateArray());
        Assert.Equal("opted_out", row.GetProperty("state").GetString());
        Assert.Equal("user", row.GetProperty("changed_by").GetString());
        Assert.False(row.TryGetProperty("email", out _));
        Assert.Equal(0L, await CountAsync(owner, "topic_subscription.removed"));

        // Only the user can come back.
        await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "news" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsUser(HttpMethod.Delete, "/v1/email/subscriptions/news"), Cancel)).StatusCode);
        var back = await JsonAsync(await client.SendAsync(AsUser(HttpMethod.Post, "/v1/email/subscriptions", new { topic = "news" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(back.GetProperty("subscribed").GetBoolean());
    }

    [Fact]
    public async Task The_console_sees_addresses_removes_subscribers_and_the_server_add_checks_the_user()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var nameless = await client.CreateUserIdAsync(project.Key, project.Id, Cancel);

        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.AddSubscriberAsync(project, "news", nameless, Cancel);
        Assert.Equal(2L, await CountAsync(owner, "topic_subscription.subscribed"));
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/topics/news/subscribers", new { user_id = Orvano.Wire.Ids.UserId.New().ToString() }), Cancel),
            (HttpStatusCode)422, "email.recipient_not_found");

        var rows = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/topics/news/subscribers", admin, project.Id), Cancel), HttpStatusCode.OK, Cancel);
        var byUser = rows.GetProperty("data").EnumerateArray().ToDictionary(r => r.GetProperty("user_id").GetString()!);
        Assert.Equal(adaEmail, byUser[ada].GetProperty("email").GetString());
        Assert.Equal("server", byUser[ada].GetProperty("changed_by").GetString());
        Assert.Equal(2, (await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/news"), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("subscriber_count").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/email/topics/news/subscribers/{ada}", admin, project.Id), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/email/topics/news/subscribers/{ada}", admin, project.Id), Cancel)).StatusCode);
        Assert.Equal(1L, await CountAsync(owner, "topic_subscription.removed"));
        Assert.Equal(1, (await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/news/subscribers?state=subscribed"), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task Keys_guests_and_agents_cannot_use_the_user_calls_and_an_agent_only_dry_runs()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.SaveSmtpAsync(admin, new { host = "smtp.example.com", port = 587, security = "starttls", from_address = "auth@example.com" }, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        var user = await client.SignedInUserAsync(project.Key, project.Id, Cancel, EmailLinkTestSupport.NewEmail());

        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/email/subscriptions"), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Get, "/v1/email/subscriptions", project.Id), Cancel), HttpStatusCode.Unauthorized, "auth.required");

        // A user cannot reach the server or console operations.
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/emails", user.AccessToken, project.Id, new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/topics", user.AccessToken, project.Id), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // A key without the email scopes.
        var (_, authOnly) = await client.CreateKeyAsync(admin, project.Id, Cancel, [Orvano.Wire.Api.ApiScopes.AuthRead]);
        await ProblemAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, "/v1/topics", authOnly, project.Id), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        // An agent with email.write: a real send, add or delete is refused, a dry run answers and writes nothing.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project.Id, Cancel, [Orvano.Wire.Api.ApiScopes.EmailRead, Orvano.Wire.Api.ApiScopes.EmailWrite]);
        object send = new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" };
        await ProblemAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/emails", agent, null, send), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/topics/news/subscribers", agent, null, new { user_id = ada }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Delete, "/v1/topics/news", agent), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/emails", agent, null, send, dryRun: true), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/topics/news/subscribers", agent, null, new { user_id = ada }, dryRun: true), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Delete, "/v1/topics/news", agent, dryRun: true), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.topic_subscriptions", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.topics", Cancel));

        // An agent may create a topic for real.
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/topics", agent, null, new { key = "tips", name = "Tips" }), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_user_removes_their_subscription_rows()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("email_users", Cancel);
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        var (grace, _) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.AddSubscriberAsync(project, "news", grace, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, $"/v1/users/{ada}"), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("email_users", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.topic_subscriptions", Cancel));
        Assert.Equal(grace, (await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/topics/news/subscribers"), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data")[0].GetProperty("user_id").GetString());
    }
}
