using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;
using static Orvano.IntegrationTests.WebhookTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0058: the log's reads, replay, recover, the test send, who may do each, and the automatic off (AC-8 to AC-17).</summary>
public sealed class WebhookReplayTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Posts = ["db.default.posts.*"];

    private static readonly object[] PostsTable = Table("posts", ("title", "text"));

    [Fact]
    public async Task A_replay_sends_the_same_message_again_and_is_refused_while_open_off_or_past_20_tries()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(302, location: "https://elsewhere.example.com/");
        await client.InsertAsync(key, project, "posts", new { title = "again" });
        await host.DeliverWebhooksAsync(owner);
        var messageId = await OnlyMessageAsync(client, admin, project, id);

        var replayed = await JsonAsync(await client.SendAsync(Replay(admin, project, id, messageId), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("pending", replayed.GetProperty("status").GetString());
        await ProblemAsync(await client.SendAsync(Replay(admin, project, id, messageId), Cancel), HttpStatusCode.Conflict, "webhook_message.not_final");
        await host.DeliverWebhooksAsync(owner);

        Assert.Equal(["1 first failed redirect 302", "2 replay succeeded - 200"], await AttemptsAsync(owner, project));
        var requests = receiver.Requests.ToArray();
        Assert.Equal(requests[0].Header("webhook-id"), requests[1].Header("webhook-id"));
        Assert.Equal(requests[0].Body, requests[1].Body);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'webhook_message.replayed'", Cancel));

        await ExecuteAsync(owner, "UPDATE webhooks.messages SET attempt_count = 20", Cancel);
        await ProblemAsync(await client.SendAsync(Replay(admin, project, id, messageId), Cancel), HttpStatusCode.Conflict, "webhook_message.attempt_limit");

        await ExecuteAsync(owner, "UPDATE webhooks.messages SET attempt_count = 2", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Replay(admin, project, id, messageId), Cancel), HttpStatusCode.Conflict, "webhook.disabled");
    }

    [Fact]
    public async Task A_message_of_another_webhook_or_project_is_not_found()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        var second = (await client.CreateWebhookAsync(admin, project, receiver.Url("/second"), ["user.created"])).GetProperty("id").GetString()!;
        var elsewhere = (await client.CreateWebhookAsync(admin, other, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        await client.InsertAsync(key, project, "posts", new { title = "mine" });
        await host.DeliverWebhooksAsync(owner);
        var messageId = await OnlyMessageAsync(client, admin, project, id);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{second}/messages/{messageId}", admin, project), Cancel), HttpStatusCode.NotFound, "webhook_message.not_found");
        await ProblemAsync(await client.SendAsync(Replay(admin, project, second, messageId), Cancel), HttpStatusCode.NotFound, "webhook_message.not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{elsewhere}/messages/{messageId}", admin, other), Cancel), HttpStatusCode.NotFound, "webhook_message.not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", admin, other), Cancel), HttpStatusCode.NotFound, "webhook.not_found");
        await ProblemAsync(await client.SendAsync(Replay(admin, other, id, messageId), Cancel), HttpStatusCode.NotFound, "webhook.not_found");
    }

    [Fact]
    public async Task Recover_replays_the_failed_messages_of_a_period_and_the_list_filters_by_status()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(302, location: "https://elsewhere.example.com/");
        receiver.Next(302, location: "https://elsewhere.example.com/");
        for (var i = 0; i < 3; i++)
        {
            await client.InsertAsync(key, project, "posts", new { title = $"post {i}" });
        }

        await host.DeliverWebhooksAsync(owner);
        var failed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages?status=failed", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, failed.GetProperty("data").GetArrayLength());

        await ProblemAsync(await client.SendAsync(Recover(admin, project, id, new { since = DateTimeOffset.UtcNow, until = DateTimeOffset.UtcNow.AddHours(-1) }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        var answer = await JsonAsync(await client.SendAsync(Recover(admin, project, id, new { since = DateTimeOffset.UtcNow.AddHours(-1) }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, answer.GetProperty("replayed").GetInt32());
        Assert.Equal(0, answer.GetProperty("skipped").GetInt32());
        await host.DeliverWebhooksAsync(owner);

        Assert.All(await MessagesAsync(owner, project), m => Assert.Equal("succeeded - 200", m));
        Assert.Equal(5, receiver.Requests.Count);
        var again = await JsonAsync(await client.SendAsync(Recover(admin, project, id, new { since = DateTimeOffset.UtcNow.AddHours(-1) }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, again.GetProperty("replayed").GetInt32());
    }

    [Fact]
    public async Task A_test_send_delivers_a_signed_webhook_test_and_stops_at_10_an_hour()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        await using var receiver = new WebhookReceiver();
        var created = await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        var (id, secret) = (created.GetProperty("id").GetString()!, created.GetProperty("secret").GetString()!);

        var message = await JsonAsync(await client.SendAsync(SendTest(admin, project, id), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(message.GetProperty("test").GetBoolean());
        Assert.Equal("webhook.test", message.GetProperty("event_type").GetString());
        await host.DeliverWebhooksAsync(owner);

        var request = Assert.Single(receiver.Requests);
        Assert.True(request.Verifies(secret));
        Assert.Equal("webhook.test", request.Json.GetProperty("type").GetString());
        Assert.Equal(id, request.Json.GetProperty("data").GetProperty("webhook_id").GetString());
        Assert.Equal(message.GetProperty("id").GetString(), request.Header("webhook-id"));

        for (var i = 1; i < 10; i++)
        {
            await JsonAsync(await client.SendAsync(SendTest(admin, project, id), Cancel), HttpStatusCode.OK, Cancel);
        }

        var refused = await client.SendAsync(SendTest(admin, project, id), Cancel);
        Assert.True(refused.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        await ProblemAsync(refused, HttpStatusCode.TooManyRequests, "webhook.test_limit_reached");
    }

    [Fact]
    public async Task A_viewer_reads_the_log_a_developer_replays_and_an_agent_needs_admin_for_a_body()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        await client.InsertAsync(key, project, "posts", new { title = "read me" });
        await host.DeliverWebhooksAsync(owner);
        var messageId = await OnlyMessageAsync(client, admin, project, id);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Replay(viewer, project, id, messageId), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(SendTest(viewer, project, id), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Recover(viewer, project, id, new { since = DateTimeOffset.UtcNow.AddHours(-1) }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite]);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/webhooks/{id}/messages", writer, project), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", writer, project), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/webhooks/{id}/messages/{messageId}/replay", writer, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/webhooks/{id}/send_test", writer, project, new { }), Cancel), HttpStatusCode.OK, Cancel);

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead]);
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/webhooks/{id}/send_test", reader, project, new { }), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        var (_, trusted) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, "admin"]);
        var detail = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", trusted, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Contains("read me", detail.GetProperty("body").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_and_a_user_are_refused_on_every_log_operation()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var id = (await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/orvano", ["*"])).GetProperty("id").GetString()!;
        const string Message = "msg_01k0000000000000000000000";

        (HttpMethod Method, string Path, object? Body)[] operations =
        [
            (HttpMethod.Get, $"/v1/webhooks/{id}/messages", null),
            (HttpMethod.Get, $"/v1/webhooks/{id}/messages/{Message}", null),
            (HttpMethod.Post, $"/v1/webhooks/{id}/messages/{Message}/replay", new { }),
            (HttpMethod.Post, $"/v1/webhooks/{id}/recover", new { since = DateTimeOffset.UtcNow.AddHours(-1) }),
            (HttpMethod.Post, $"/v1/webhooks/{id}/send_test", new { }),
        ];
        foreach (var (method, path, body) in operations)
        {
            await ProblemAsync(await client.SendAsync(WithKey(method, path, key, project, body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            await ProblemAsync(await client.SendAsync(WithUser(method, path, user.AccessToken, project, body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }
    }

    [Fact]
    public async Task An_endpoint_failing_for_5_days_turns_off_cancels_its_queue_and_queues_the_admin_email()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url("/hook?token=hidden"), Posts)).GetProperty("id").GetString()!;

        // It has failed since six days ago; this final failure passes the mark.
        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET failing_since = $1", Cancel, clock.GetUtcNow().AddDays(-6));
        receiver.Next(302, location: "https://elsewhere.example.com/");
        receiver.Next(500);
        await client.InsertAsync(key, project, "posts", new { title = "last" });
        await host.DeliverWebhooksAsync(owner, clock);

        var off = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal("failing", off.GetProperty("disabled_reason").GetString());
        await host.Relay().RelayOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'webhook.disabled'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account' AND payload::text LIKE '%webhook_disabled%'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account' AND payload::text LIKE '%token=hidden%'", Cancel));
        Assert.NotNull(await ScalarAsync<DateTime?>(owner, "SELECT disabled_notified_at FROM webhooks.endpoints", Cancel));

        // An off endpoint queues nothing new, and the notice is not sent twice.
        await client.InsertAsync(key, project, "posts", new { title = "after" });
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Single(receiver.Requests);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));

        // Turning it back on starts health again.
        var on = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = true }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, on.GetProperty("disabled_reason").ValueKind);
        Assert.Equal(JsonValueKind.Null, on.GetProperty("failing_since").ValueKind);
    }

    [Fact]
    public async Task A_member_turned_off_endpoint_cancels_its_open_messages_and_a_test_send_still_goes()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(500);
        await client.InsertAsync(key, project, "posts", new { title = "waiting" });
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Equal(["retrying http_status 500"], await MessagesAsync(owner, project));

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["canceled endpoint_disabled 500"], await MessagesAsync(owner, project));
        await ProblemAsync(await client.SendAsync(Recover(admin, project, id, new { since = clock.GetUtcNow().AddHours(-1) }), Cancel), HttpStatusCode.Conflict, "webhook.disabled");

        await JsonAsync(await client.SendAsync(SendTest(admin, project, id), Cancel), HttpStatusCode.OK, Cancel);
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Equal(2, receiver.Requests.Count);
        Assert.Equal("webhook.test", receiver.Requests.Last().Json.GetProperty("type").GetString());
    }

    [Fact]
    public async Task The_open_message_cap_stops_replay_recover_and_test_and_a_dry_run_of_each_changes_nothing()
    {
        // Covers AC-10, AC-11, AC-12 and AC-16: webhook.backlog at the cap, recover's skipped count, and dry runs.
        var (host, owner, admin) = await StartAsync(settings: new Dictionary<string, string> { ["Webhooks:MaxPendingPerEndpoint"] = "10" });
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(302, location: "https://elsewhere.example.com/");
        await client.InsertAsync(key, project, "posts", new { title = "failed" });
        await host.DeliverWebhooksAsync(owner);
        var failed = await OnlyMessageAsync(client, admin, project, id);
        var since = DateTimeOffset.UtcNow.AddHours(-1);
        await host.Relay().RelayOnceAsync(Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events", Cancel);

        // Dry runs check everything and change nothing: no reopen, no test message, no event, no job.
        var replay = Replay(admin, project, id, failed);
        replay.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(replay, Cancel)).StatusCode);
        var recover = Recover(admin, project, id, new { since });
        recover.Headers.Add("Orvano-Dry-Run", "true");
        var counted = await JsonAsync(await client.SendAsync(recover, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1, counted.GetProperty("result").GetProperty("replayed").GetInt32());
        var test = SendTest(admin, project, id);
        test.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(test, Cancel)).StatusCode);
        await host.DeliverWebhooksAsync(owner);
        await host.Relay().RelayOnceAsync(Cancel);
        Assert.Equal(["failed redirect 302"], await MessagesAsync(owner, project));
        Assert.Single(receiver.Requests);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events", Cancel));

        // Ten open messages fill the endpoint's queue.
        for (var i = 0; i < 10; i++)
        {
            receiver.Next(500);
            await client.InsertAsync(key, project, "posts", new { title = $"open {i}" });
        }

        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(10L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages WHERE status = 'retrying'", Cancel));

        await ProblemAsync(await client.SendAsync(Replay(admin, project, id, failed), Cancel), HttpStatusCode.Conflict, "webhook.backlog");
        await ProblemAsync(await client.SendAsync(SendTest(admin, project, id), Cancel), HttpStatusCode.Conflict, "webhook.backlog");
        var skipped = await JsonAsync(await client.SendAsync(Recover(admin, project, id, new { since }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, skipped.GetProperty("replayed").GetInt32());
        Assert.Equal(1, skipped.GetProperty("skipped").GetInt32());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages WHERE status = 'failed'", Cancel));
    }

    [Fact]
    public async Task The_off_notice_goes_once_and_not_at_all_once_a_member_turned_the_endpoint_back_on()
    {
        // Covers AC-14: the notify job checks disabled_notified_at and that the endpoint is still off for that same off.
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET failing_since = $1", Cancel, clock.GetUtcNow().AddDays(-6));
        receiver.Next(302, location: "https://elsewhere.example.com/");
        await client.InsertAsync(key, project, "posts", new { title = "last" });
        await host.DeliverWebhooksAsync(owner, clock);
        // One email.send_account job per admin, queued in the same transaction that records disabled_notified_at.
        Assert.Equal(1L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account' AND payload::text LIKE '%webhook_disabled%'", Cancel));
        var notifiedAt = await ScalarAsync<DateTime>(owner, "SELECT disabled_notified_at FROM webhooks.endpoints", Cancel);

        // The same notice again (a job run twice) sends nothing more and leaves the record alone.
        clock.Advance(TimeSpan.FromMinutes(1));
        var disabledAt = new DateTimeOffset(await ScalarAsync<DateTime>(owner, "SELECT disabled_at FROM webhooks.endpoints", Cancel));
        var payload = new NotifyDisabledPayload(Orvano.Wire.Ids.WebhookId.Parse(id, null), Orvano.Wire.Ids.ProjectId.Parse(project, null), disabledAt, "redirect");
        await host.EnqueueJobAsync(WebhookJobs.NotifyDisabled, payload, Cancel);
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Equal(notifiedAt, await ScalarAsync<DateTime>(owner, "SELECT disabled_notified_at FROM webhooks.endpoints", Cancel));

        // A notice whose off was undone by a member before it ran sends nothing.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = true }), Cancel)).StatusCode);
        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET disabled_notified_at = NULL", Cancel);
        await host.EnqueueJobAsync(WebhookJobs.NotifyDisabled, payload, Cancel);
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Null(await ScalarAsync<DateTime?>(owner, "SELECT disabled_notified_at FROM webhooks.endpoints", Cancel));
    }

    [Fact]
    public async Task Turning_a_webhook_off_counts_its_canceled_messages_once_and_a_dry_run_counts_none()
    {
        // Covers AC-15 and AC-21: orvano.webhooks.messages counts only messages that ended.
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(500);
        await client.InsertAsync(key, project, "posts", new { title = "open" });
        await host.DeliverWebhooksAsync(owner);

        var meters = host.Services.GetRequiredService<IMeterFactory>();
        long canceled = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.webhooks.messages" && ReferenceEquals(instrument.Meter.Scope, meters))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref canceled, value));
        listener.Start();

        var dry = InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = false });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["retrying http_status 500"], await MessagesAsync(owner, project));
        Assert.Equal(0, Interlocked.Read(ref canceled));

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["canceled endpoint_disabled 500"], await MessagesAsync(owner, project));
        Assert.Equal(1, Interlocked.Read(ref canceled));
    }

    [Fact]
    public async Task A_message_read_while_a_try_ends_shows_the_message_and_its_tries_of_one_moment()
    {
        // Covers AC-9.
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        await client.InsertAsync(key, project, "posts", new { title = "one" });
        await host.DeliverWebhooksAsync(owner);
        var messageId = await OnlyMessageAsync(client, admin, project, id);

        // The message as it was before its try, and that try's own writes held open until the read waits for the log.
        await ExecuteAsync(owner, "CREATE TABLE webhooks.ended AS SELECT * FROM webhooks.attempts", Cancel);
        await ExecuteAsync(owner, "DELETE FROM webhooks.attempts", Cancel);
        await ExecuteAsync(owner,
            "UPDATE webhooks.messages SET status = 'pending', attempt_count = 0, next_attempt_at = now(), next_trigger = 'first', completed_at = NULL, response_status = NULL, duration_ms = NULL", Cancel);
        await using var ending = new NpgsqlConnection(owner);
        await ending.OpenAsync(Cancel);
        await using var transaction = await ending.BeginTransactionAsync(Cancel);
        await using (var end = new NpgsqlCommand("""
            LOCK TABLE webhooks.attempts IN ACCESS EXCLUSIVE MODE;
            INSERT INTO webhooks.attempts SELECT * FROM webhooks.ended;
            UPDATE webhooks.messages SET status = 'succeeded', attempt_count = 1, next_attempt_at = NULL, next_trigger = NULL, completed_at = now(), response_status = 200;
            """, ending, transaction))
        {
            await end.ExecuteNonQueryAsync(Cancel);
        }

        var reading = client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", admin, project), Cancel);
        await LockWaits.UntilBlockedAsync(postgres.SuperuserFor(owner), "webhooks.attempts", reading, Cancel);
        await transaction.CommitAsync(Cancel);
        var read = await JsonAsync(await reading, HttpStatusCode.OK, Cancel);

        Assert.Equal("pending", read.GetProperty("status").GetString());
        Assert.Equal(0, read.GetProperty("attempt_count").GetInt32());
        Assert.Empty(read.GetProperty("attempts").EnumerateArray());
        await ExecuteAsync(owner, "DROP TABLE webhooks.ended", Cancel);
    }

    private static async Task<string> OnlyMessageAsync(HttpClient client, TestSession admin, string project, string webhookId)
    {
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{webhookId}/messages", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        return Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString()!;
    }

    private static HttpRequestMessage Replay(TestSession session, string project, string webhookId, string messageId) =>
        InProject(HttpMethod.Post, $"/v1/webhooks/{webhookId}/messages/{messageId}/replay", session, project, new { });

    private static HttpRequestMessage Recover(TestSession session, string project, string webhookId, object body) =>
        InProject(HttpMethod.Post, $"/v1/webhooks/{webhookId}/recover", session, project, body);

    private static HttpRequestMessage SendTest(TestSession session, string project, string webhookId) =>
        InProject(HttpMethod.Post, $"/v1/webhooks/{webhookId}/send_test", session, project, new { });

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null, IReadOnlyDictionary<string, string>? settings = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IWebhookJitter>(new FixedJitter()));
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });

    private sealed class FixedJitter : IWebhookJitter
    {
        public double Next() => 1.0;
    }
}
