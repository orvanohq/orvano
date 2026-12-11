using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Scheduled sends, the dispatch and cancel (spec 0056, AC-9 to AC-13), on a clock the test moves.</summary>
public sealed class ScheduledSendTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ManualClock NewClock() => new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock clock, IReadOnlyDictionary<string, string>? more = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, more, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));

    private static string At(DateTimeOffset time) => time.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<JsonElement> CancelAsync(HttpClient client, EmailProject project, string send, HttpStatusCode status = HttpStatusCode.OK) =>
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, $"/v1/emails/{send}/cancel"), Cancel), status, Cancel);

    // covers: AC-9, AC-11, AC-12, AC-15
    [Fact]
    public async Task A_scheduled_send_waits_for_its_time_then_reaches_the_topic_subscribers_of_that_time()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        await client.CreateTopicAsync(project, "digest", Cancel);
        var sendAt = clock.GetUtcNow().AddHours(2);

        // The topic is empty today; a subscriber who joins before the time still gets it.
        var send = await client.SendEmailAsync(project, new { topic = "digest", subject = "Digest", text = "Hi", send_at = At(sendAt) }, Cancel);
        var id = send.GetProperty("id").GetString()!;
        Assert.Equal("scheduled", send.GetProperty("status").GetString());
        Assert.Equal(sendAt, send.GetProperty("send_at").GetDateTimeOffset());
        Assert.Equal(0, send.GetProperty("recipients").GetProperty("estimated").GetInt32());
        Assert.Equal(sendAt.UtcDateTime, await ScalarAsync<DateTime>(owner, "SELECT run_at FROM core.jobs WHERE kind = 'email.expand_send'", Cancel));

        clock.Advance(TimeSpan.FromHours(1));
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "digest", ada, Cancel);
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());
        var empty = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{id}/messages"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(empty.GetProperty("data").EnumerateArray());
        Assert.Equal("scheduled", (await client.GetSendAsync(project, id, Cancel)).GetProperty("status").GetString());

        // One who joins after the time does not.
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        var (late, lateEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "digest", late, Cancel);
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());

        await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(lateEmail, Cancel));
        var done = await client.GetSendAsync(project, id, Cancel);
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal(1, done.GetProperty("recipients").GetProperty("estimated").GetInt32());
        Assert.True(await ScalarAsync<bool>(owner, "SELECT dispatched_at IS NOT NULL FROM email.sends", Cancel));

        // AC-15: one item per recipient, no address.
        var messages = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{id}/messages?status=sent"), Cancel), HttpStatusCode.OK, Cancel);
        var item = Assert.Single(messages.GetProperty("data").EnumerateArray());
        Assert.Equal(ada, item.GetProperty("user_id").GetString());
        Assert.False(item.TryGetProperty("to", out _));
        Assert.DoesNotContain(adaEmail, messages.GetRawText(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{id}/messages?status=lost"), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Get, $"/v1/emails/{Orvano.Wire.Ids.EmailSendId.New()}/messages"), Cancel),
            HttpStatusCode.NotFound, "email.send_not_found");

        // The dispatch wrote no event: only the create.
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'email_send.%'", Cancel));
    }

    // covers: AC-9, the time must be ahead and at most 30 days away.
    [Fact]
    public async Task A_time_in_the_past_or_past_30_days_is_refused()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);

        foreach (var at in new[] { clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(-1), clock.GetUtcNow().AddDays(30).AddSeconds(1) })
        {
            var problem = await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
                new { user_ids = new[] { ada }, subject = "Hi", text = "Hi", send_at = At(at) }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("send_at", Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
        }

        // Any offset; stored in UTC.
        var ahead = clock.GetUtcNow().AddDays(30).ToOffset(TimeSpan.FromHours(5));
        var send = await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Hi", text = "Hi", send_at = At(ahead) }, Cancel);
        Assert.Equal(ahead.UtcDateTime, send.GetProperty("send_at").GetDateTimeOffset().UtcDateTime);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
    }

    // covers: AC-13, cancel, cancel again, the job that then ends without sending, and the refusals.
    [Fact]
    public async Task A_scheduled_send_is_canceled_once_and_a_dispatched_one_cannot_be()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var send = await client.SendEmailAsync(project,
            new { user_ids = new[] { ada }, subject = "Later", text = "Later", send_at = At(clock.GetUtcNow().AddHours(1)) }, Cancel);
        var id = send.GetProperty("id").GetString()!;

        // A dry run answers the canceled send and writes nothing.
        var dry = project.Key(HttpMethod.Post, $"/v1/emails/{id}/cancel");
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var dryBody = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("canceled", dryBody.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal("scheduled", (await client.GetSendAsync(project, id, Cancel)).GetProperty("status").GetString());

        var canceled = await CancelAsync(client, project, id);
        Assert.Equal("canceled", canceled.GetProperty("status").GetString());
        Assert.Equal("The send was canceled.", canceled.GetProperty("error").GetString());
        Assert.NotEqual(JsonValueKind.Null, canceled.GetProperty("canceled_at").ValueKind);
        Assert.Equal(1, canceled.GetProperty("recipients").GetProperty("estimated").GetInt32());

        // Again: 200, nothing written; through the console twin too.
        await CancelAsync(client, project, id);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/email/sends/{id}/cancel", admin, project.Id), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel));
        Assert.Contains("\"caller\"", await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel),
            StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromHours(2));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(adaEmail, Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));

        // A send now is dispatched by its first run, and then cannot be canceled.
        var now = await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Now", text = "Now" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, $"/v1/emails/{now.GetProperty("id").GetString()}/cancel"), Cancel),
            HttpStatusCode.Conflict, "email.send_not_cancelable");
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, $"/v1/emails/{Orvano.Wire.Ids.EmailSendId.New()}/cancel"), Cancel),
            HttpStatusCode.NotFound, "email.send_not_found");
    }

    // covers: AC-11, a revoked key stops its scheduled send.
    [Fact]
    public async Task A_send_whose_key_was_revoked_is_canceled_at_its_time()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var send = await client.SendEmailAsync(project,
            new { user_ids = new[] { ada }, subject = "Later", text = "Later", send_at = At(clock.GetUtcNow().AddHours(1)) }, Cancel);
        var key = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/api_key"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{key.GetProperty("id").GetString()}", admin, project.Id), Cancel)).StatusCode);

        clock.Advance(TimeSpan.FromHours(1));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());

        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(adaEmail, Cancel));
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/email/sends/{send.GetProperty("id").GetString()}", admin, project.Id), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("canceled", read.GetProperty("status").GetString());
        Assert.Equal("The key that made this send was revoked.", read.GetProperty("error").GetString());
        var payload = await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel);
        Assert.Contains("creator_lost_access", payload, StringComparison.Ordinal);
        Assert.Equal("system", await ScalarAsync<string>(owner, "SELECT actor_type FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel));
    }

    // covers: AC-11, a member who can no longer send stops their scheduled send; a member who still can does not.
    [Fact]
    public async Task A_send_whose_member_became_a_viewer_is_canceled_at_its_time()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var (member, developer) = await host.JoinAsync(admin, "developer", Cancel, $"{Guid.NewGuid():N}@example.com");
        var later = At(clock.GetUtcNow().AddHours(1));
        var demoted = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/sends", developer, project.Id,
            new { user_ids = new[] { ada }, subject = "Demoted", text = "Hi", send_at = later }), Cancel), HttpStatusCode.Created, Cancel);
        var kept = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/sends", admin, project.Id,
            new { user_ids = new[] { ada }, subject = "Kept", text = "Hi", send_at = later }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/members/{member}", admin, null, new { role = "viewer" }), Cancel),
            HttpStatusCode.OK, Cancel);

        clock.Advance(TimeSpan.FromHours(1));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());

        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        Assert.Equal("Kept", message.GetProperty("Subject").GetString());
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/email/sends/{demoted.GetProperty("id").GetString()}", admin, project.Id),
            Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("The member who made this send can no longer send.", read.GetProperty("error").GetString());
        Assert.Equal("done", (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/email/sends/{kept.GetProperty("id").GetString()}", admin,
            project.Id), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("status").GetString());
    }

    // covers: AC-11, a send that could not start within 24 hours of its time is canceled.
    [Fact]
    public async Task A_send_that_runs_more_than_24_hours_late_is_canceled()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        var send = await client.SendEmailAsync(project,
            new { user_ids = new[] { ada }, subject = "Late", text = "Late", send_at = At(clock.GetUtcNow().AddMinutes(5)) }, Cancel);

        clock.Advance(TimeSpan.FromHours(25));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());

        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(adaEmail, Cancel));
        var read = await client.GetSendAsync(project, send.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("canceled", read.GetProperty("status").GetString());
        Assert.Equal("The send could not start within 24 hours of its time.", read.GetProperty("error").GetString());
        Assert.Contains("too_late", await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel),
            StringComparison.Ordinal);
    }

    // covers: AC-10, the limit counts by send_at; a canceled send gives its room back.
    [Fact]
    public async Task The_daily_limit_counts_scheduled_sends_at_their_time()
    {
        var clock = NewClock();
        var (host, _, admin) = await StartAsync(clock, new Dictionary<string, string> { ["Email:Sending:DailyRecipientLimit"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (a, _) = await client.NewUserAsync(project, Cancel);
        var (b, _) = await client.NewUserAsync(project, Cancel);
        var start = clock.GetUtcNow();

        var soon = await client.SendEmailAsync(project, new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi", send_at = At(start.AddHours(2)) }, Cancel);

        // A send now shares a window with it, and the room does not free up by waiting, so no time is named.
        var now = await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi" }), Cancel), HttpStatusCode.TooManyRequests, "email.send_limit_reached");
        Assert.Contains("already use 2", now.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("frees up", now.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A day and more after it is another window.
        await client.SendEmailAsync(project, new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi", send_at = At(start.AddHours(27)) }, Cancel);
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/emails",
            new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi", send_at = At(start.AddHours(20)) }), Cancel),
            HttpStatusCode.TooManyRequests, "email.send_limit_reached");

        await CancelAsync(client, project, soon.GetProperty("id").GetString()!);
        await client.SendEmailAsync(project, new { user_ids = new[] { a, b }, subject = "Hi", text = "Hi" }, Cancel);
    }

    // covers: AC-11, a topic that grew past the limit by the send time cancels the send.
    [Fact]
    public async Task A_topic_that_grew_past_the_limit_by_its_time_cancels_the_send()
    {
        var clock = NewClock();
        var (host, owner, admin) = await StartAsync(clock, new Dictionary<string, string> { ["Email:Sending:DailyRecipientLimit"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var emails = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var (user, email) = await client.NewUserAsync(project, Cancel);
            emails.Add(email);
            if (i == 0)
            {
                await client.AddSubscriberAsync(project, "news", user, Cancel);
                await client.SendEmailAsync(project, new { topic = "news", subject = "News", text = "Hi", send_at = At(clock.GetUtcNow().AddHours(1)) }, Cancel);
            }
            else
            {
                await client.AddSubscriberAsync(project, "news", user, Cancel);
            }
        }

        clock.Advance(TimeSpan.FromHours(1));
        await host.DrainEmailAsync(owner, Cancel, clock.GetUtcNow());

        foreach (var email in emails)
        {
            Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(email, Cancel));
        }

        Assert.Equal("The daily sending limit was reached when this send was due.", await ScalarAsync<string>(owner, "SELECT error FROM email.sends", Cancel));
        Assert.Contains("limit_reached", await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'email_send.canceled'", Cancel),
            StringComparison.Ordinal);
    }
}
