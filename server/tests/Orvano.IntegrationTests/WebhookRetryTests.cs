using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Webhooks.Cleanup;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.WebhookTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0058: retries on the table, the lane and its lease, the guard on every try, and what the log keeps (AC-1 to AC-7).</summary>
public sealed class WebhookRetryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Posts = ["db.default.posts.*"];

    private static readonly object[] PostsTable = Table("posts", ("title", "text"));

    private static readonly TimeSpan[] Waits =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6), TimeSpan.FromHours(15)];

    [Fact]
    public async Task A_failing_receiver_is_tried_again_on_the_table_with_the_same_id_and_body_until_it_answers()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var secret = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("secret").GetString()!;

        receiver.Next(500);
        receiver.Next(503);
        await client.InsertAsync(key, project, "posts", new { title = "again" });
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Equal(["retrying http_status 500"], await MessagesAsync(owner, project));

        // Nothing goes before the wait is over.
        clock.Advance(TimeSpan.FromSeconds(9));
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Single(receiver.Requests);

        clock.Advance(TimeSpan.FromSeconds(1));
        await host.DeliverWebhooksAsync(owner, clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.DeliverWebhooksAsync(owner, clock);

        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
        Assert.Equal(["1 first failed http_status 500", "2 retry failed http_status 503", "3 retry succeeded - 200"], await AttemptsAsync(owner, project));
        var requests = receiver.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Single(requests.Select(r => r.Header("webhook-id")).Distinct());
        Assert.Single(requests.Select(r => Convert.ToBase64String(r.Body)).Distinct());
        Assert.Equal(3, requests.Select(r => r.Header("webhook-timestamp")).Distinct().Count());
        Assert.All(requests, r => Assert.True(r.Verifies(secret)));
        var start = clock.GetUtcNow() - TimeSpan.FromSeconds(70);
        Assert.Equal([start.ToUnixTimeSeconds(), start.AddSeconds(10).ToUnixTimeSeconds(), start.AddSeconds(70).ToUnixTimeSeconds()],
            requests.Select(r => long.Parse(r.Header("webhook-timestamp")!, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task A_receiver_that_never_answers_gets_8_tries_within_24_hours_then_the_message_fails()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        for (var i = 0; i < 9; i++)
        {
            receiver.Next(500);
        }

        var made = clock.GetUtcNow();
        await client.InsertAsync(key, project, "posts", new { title = "never" });
        await host.DeliverWebhooksAsync(owner, clock);
        foreach (var wait in Waits)
        {
            clock.Advance(wait);
            await host.DeliverWebhooksAsync(owner, clock);
        }

        Assert.Equal(8, receiver.Requests.Count);
        Assert.Equal(["failed http_status 500"], await MessagesAsync(owner, project));
        Assert.True(clock.GetUtcNow() < made + TimeSpan.FromHours(24));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'webhooks.deliver' AND state = 'queued'", Cancel));

        clock.Advance(TimeSpan.FromDays(1));
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Equal(8, receiver.Requests.Count);
    }

    [Fact]
    public async Task A_retry_checks_the_address_again_and_a_name_that_moved_to_a_denied_address_fails_at_once()
    {
        var clock = new ManualClock();
        var dns = new SwitchableDns(IPAddress.Loopback);
        var (host, owner, admin) = await StartAsync(clock, new Dictionary<string, string> { ["Webhooks:AllowPrivateRanges"] = "127.0.0.0/8" },
            services => services.Replace(ServiceDescriptor.Singleton<IOutboundDns>(dns)));
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, $"http://hooks.example.com:{receiver.Port}/hook", Posts);

        receiver.Next(500);
        await client.InsertAsync(key, project, "posts", new { title = "rebind" });
        await host.DeliverWebhooksAsync(owner, clock);
        dns.Answer = IPAddress.Parse("10.1.2.3");
        clock.Advance(TimeSpan.FromSeconds(10));
        await host.DeliverWebhooksAsync(owner, clock);

        Assert.Single(receiver.Requests);
        Assert.Equal(["1 first failed http_status 500", "2 retry failed address_not_allowed -"], await AttemptsAsync(owner, project));
        Assert.Equal(["failed address_not_allowed -"], await MessagesAsync(owner, project));
    }

    [Fact]
    public async Task One_endpoint_has_one_try_in_flight_and_a_live_lease_keeps_a_second_lane_out()
    {
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        for (var i = 0; i < 4; i++)
        {
            receiver.Next(200, delay: TimeSpan.FromMilliseconds(200));
            await client.InsertAsync(key, project, "posts", new { title = $"post {i}" });
        }

        // Extra lanes for the same endpoint, queued beside the consumer's: the lease lets one of them send.
        var payload = new DeliverPayload(WebhookId.Parse(id, null), ProjectId.Parse(project, null));
        for (var i = 0; i < 3; i++)
        {
            await host.EnqueueJobAsync(WebhookJobs.Deliver, payload, Cancel);
        }

        await host.DeliverWebhooksAsync(owner);

        Assert.Equal(4, receiver.Requests.Count);
        Assert.Equal(1, receiver.MostInFlight);
        Assert.Equal(["post 0", "post 1", "post 2", "post 3"], receiver.Requests.Select(r => r.Json.GetProperty("data").GetProperty("row").GetProperty("title").GetString()));
        Assert.All(await MessagesAsync(owner, project), m => Assert.Equal("succeeded - 200", m));
    }

    [Fact]
    public async Task A_lease_left_by_a_dead_lane_runs_out_and_the_sweep_restarts_the_lane()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);

        // A lane that died mid send left its lease.
        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET dispatch_until = $1, dispatch_token = gen_random_uuid()", Cancel, clock.GetUtcNow().AddSeconds(70));
        await client.InsertAsync(key, project, "posts", new { title = "stuck" });
        await host.DeliverWebhooksAsync(owner, clock);
        Assert.Empty(receiver.Requests);
        Assert.Equal(["pending - -"], await MessagesAsync(owner, project));

        clock.Advance(TimeSpan.FromMinutes(5));
        await host.EnqueueJobAsync(WebhookJobs.Dispatch, NoPayload.Value, Cancel);
        await host.DeliverWebhooksAsync(owner, clock);

        Assert.Single(receiver.Requests);
        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints WHERE dispatch_until IS NOT NULL OR dispatch_token IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task The_log_keeps_the_request_and_answer_capped_with_every_signature_cookie_and_secret_redacted()
    {
        var loopback = new OutboundAddressRule([IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("::1/128")]);
        var (host, owner, admin) = await StartAsync(null, null, services => services.Replace(ServiceDescriptor.Singleton(new WebhookGuard(loopback, true, loopback))));
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var created = await client.CreateWebhookAsync(admin, project, receiver.Url("/hook?token=hidden"), Posts);
        var (id, secret) = (created.GetProperty("id").GetString()!, created.GetProperty("secret").GetString()!);

        var echoed = "v1," + new string('A', 43) + "=";
        var body = Encoding.UTF8.GetBytes($"echo {echoed} {secret} ").Concat(new byte[] { 0, 0xFF }).Concat(Encoding.ASCII.GetBytes(new string('x', 10_240))).ToArray();
        receiver.Next(500, body: body, headers: [("Set-Cookie", "session=abc"), ("X-Echo", secret), ("WWW-Authenticate", "Basic realm=x")]);
        await client.InsertAsync(key, project, "posts", new { title = "logged" });
        await host.DeliverWebhooksAsync(owner);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var messageId = Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString()!;
        var message = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var attempt = Assert.Single(message.GetProperty("attempts").EnumerateArray());
        var sent = Assert.Single(receiver.Requests);

        Assert.Equal(Encoding.UTF8.GetString(sent.Body), message.GetProperty("body").GetString());
        Assert.Equal("POST", attempt.GetProperty("request_method").GetString());
        Assert.Equal($"http://127.0.0.1:{receiver.Port}/hook?redacted", attempt.GetProperty("request_url").GetString());
        var requestHeaders = Headers(attempt.GetProperty("request_headers"));
        Assert.Equal("v1,[redacted]", requestHeaders["webhook-signature"]);
        Assert.Equal(messageId, requestHeaders["webhook-id"]);
        Assert.Equal(500, attempt.GetProperty("response_status").GetInt32());
        Assert.False(attempt.GetProperty("response_withheld").GetBoolean());
        Assert.True(attempt.GetProperty("response_truncated").GetBoolean());
        var responseHeaders = Headers(attempt.GetProperty("response_headers"));
        Assert.Equal("[redacted]", responseHeaders["set-cookie"]);
        Assert.Equal("[redacted]", responseHeaders["x-echo"]);
        Assert.Equal("[redacted]", responseHeaders["www-authenticate"]);
        Assert.All(responseHeaders.Keys, name => Assert.Equal(name.ToLowerInvariant(), name));
        var kept = attempt.GetProperty("response_body").GetString()!;
        Assert.StartsWith("echo [redacted] [redacted] ��", kept, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 4_096 + 8);

        // AC-6: no row anywhere holds the secret or a usable signature.
        var signature = sent.Header("webhook-signature")!;
        foreach (var table in new[] { "webhooks.attempts", "webhooks.messages", "core.events", "core.audit_events" })
        {
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} t WHERE t::text LIKE '%' || $1 || '%' OR t::text LIKE '%' || $2 || '%'",
                Cancel, secret["whsec_".Length..], signature[3..]));
        }
    }

    [Fact]
    public async Task An_answer_from_an_address_allowed_only_by_a_private_range_is_withheld()
    {
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(500, body: "internal service secrets"u8.ToArray(), headers: [("X-Internal", "yes")]);
        await client.InsertAsync(key, project, "posts", new { title = "inside" });
        await host.DeliverWebhooksAsync(owner);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var messageId = Assert.Single(list.GetProperty("data").EnumerateArray()).GetProperty("id").GetString()!;
        var message = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{messageId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var attempt = Assert.Single(message.GetProperty("attempts").EnumerateArray());
        Assert.Equal(500, attempt.GetProperty("response_status").GetInt32());
        Assert.True(attempt.GetProperty("response_withheld").GetBoolean());
        Assert.Equal(JsonValueKind.Null, attempt.GetProperty("response_headers").ValueKind);
        Assert.Equal(JsonValueKind.Null, attempt.GetProperty("response_body").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.attempts WHERE response_body IS NOT NULL OR response_headers IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task A_replay_and_a_test_send_check_the_address_again_and_send_nothing_to_a_name_that_moved()
    {
        // Covers AC-3 and AC-12: replay and test go through the same guard at connect time; a test never touches health.
        var dns = new SwitchableDns(IPAddress.Loopback);
        var (host, owner, admin) = await StartAsync(null, new Dictionary<string, string> { ["Webhooks:AllowPrivateRanges"] = "127.0.0.0/8" },
            services => services.Replace(ServiceDescriptor.Singleton<IOutboundDns>(dns)));
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, $"http://hooks.example.com:{receiver.Port}/hook", Posts)).GetProperty("id").GetString()!;
        receiver.Next(200);
        await client.InsertAsync(key, project, "posts", new { title = "delivered" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Single(receiver.Requests);

        // The name now answers the cloud metadata address, which no setting lifts.
        dns.Answer = IPAddress.Parse("169.254.169.254");
        var test = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/send_test", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await host.DeliverWebhooksAsync(owner);
        var tested = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}/messages/{test.GetProperty("id").GetString()}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("failed", tested.GetProperty("status").GetString());
        Assert.Equal("address_not_allowed", tested.GetProperty("error").GetString());
        Assert.Equal(1, tested.GetProperty("attempt_count").GetInt32());
        Assert.Null(await ScalarAsync<DateTime?>(owner, "SELECT failing_since FROM webhooks.endpoints", Cancel));

        var delivered = await MessageIdAsync(client, admin, project, id, m => !m.GetProperty("test").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/messages/{delivered}/replay", admin, project, new { }), Cancel)).StatusCode);
        await host.DeliverWebhooksAsync(owner);

        Assert.Single(receiver.Requests);
        Assert.Equal(["1 first succeeded - 200", "2 replay failed address_not_allowed -", "1 first failed address_not_allowed -"], await AttemptsAsync(owner, project));
    }

    [Fact]
    public async Task The_trim_drops_old_final_messages_with_their_tries_and_keeps_open_ones_and_a_recent_replay()
    {
        // Covers AC-8: retention counts from completed_at; an open message is never trimmed; a replay sets completed_at again.
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var id = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        receiver.Next(200);
        receiver.Next(200);
        receiver.Next(500);
        foreach (var title in new[] { "replayed", "old", "open" })
        {
            await client.InsertAsync(key, project, "posts", new { title });
        }

        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(["retrying http_status 500", "succeeded - 200", "succeeded - 200"], (await MessagesAsync(owner, project)).Order(StringComparer.Ordinal));

        // Every message is eight days old, past the 7 day retention; the open one waits for a try an hour away.
        await ExecuteAsync(owner, """
            UPDATE webhooks.messages SET created_at = now() - interval '8 days',
                completed_at = CASE WHEN completed_at IS NULL THEN NULL ELSE now() - interval '8 days' END,
                next_attempt_at = CASE WHEN completed_at IS NULL THEN now() + interval '1 hour' ELSE next_attempt_at END
            """, Cancel);
        var replayed = await MessageIdAsync(client, admin, project, id, m => m.GetProperty("status").GetString() == "succeeded");
        receiver.Next(200);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/messages/{replayed}/replay", admin, project, new { }), Cancel)).StatusCode);
        await host.DeliverWebhooksAsync(owner);

        await host.EnqueueJobAsync(WebhookJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.DeliverWebhooksAsync(owner);

        Assert.Equal(["retrying http_status 500", "succeeded - 200"], (await MessagesAsync(owner, project)).Order(StringComparer.Ordinal));
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.attempts", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM webhooks.attempts a WHERE NOT EXISTS (SELECT 1 FROM webhooks.messages m WHERE m.id = a.message_id)", Cancel));
    }

    [Fact]
    public async Task A_message_replayed_while_the_trim_waits_for_it_stays_with_its_tries()
    {
        // Covers AC-8 and AC-10: a replay opens the message again, and an open message is never trimmed.
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        await client.InsertAsync(key, project, "posts", new { title = "a" });
        await host.DeliverWebhooksAsync(owner);
        await ExecuteAsync(owner, "UPDATE webhooks.messages SET created_at = now() - interval '8 days', completed_at = now() - interval '8 days'", Cancel);

        // The replay's own update, held open until the trim waits for the row.
        await using var replaying = new NpgsqlConnection(owner);
        await replaying.OpenAsync(Cancel);
        await using var transaction = await replaying.BeginTransactionAsync(Cancel);
        await using (var replay = new NpgsqlCommand(
            "UPDATE webhooks.messages SET status = 'pending', next_trigger = 'replay', next_attempt_at = now() + interval '1 hour', completed_at = NULL, sending_until = NULL", replaying, transaction))
        {
            Assert.Equal(1, await replay.ExecuteNonQueryAsync(Cancel));
        }

        await host.EnqueueJobAsync(WebhookJobs.TrimMessages, NoPayload.Value, Cancel);
        var trim = Task.Run(() => host.Jobs().RunJobsOnceAsync(Cancel), Cancel);
        await LockWaits.UntilBlockedAsync(postgres.SuperuserFor(owner), "DELETE FROM webhooks.messages", trim, Cancel);
        await transaction.CommitAsync(Cancel);
        await trim;

        Assert.Equal(["pending"], await ColumnAsync(owner, "SELECT status FROM webhooks.messages", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.attempts", Cancel));
    }

    [Fact]
    public async Task A_retry_that_fails_after_the_24_hours_is_the_last_one()
    {
        // Covers AC-1: the server was down while the first retry came due, and back before the trim ran.
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        for (var i = 0; i < 8; i++)
        {
            receiver.Next(500);
        }

        await client.InsertAsync(key, project, "posts", new { title = "late" });
        await host.DeliverWebhooksAsync(owner, clock);
        clock.Advance(TimeSpan.FromHours(25));
        await host.DeliverWebhooksAsync(owner, clock);

        Assert.Equal(["1 first failed http_status 500", "2 retry failed http_status 500"], await AttemptsAsync(owner, project));
        Assert.Equal(["failed http_status 500"], await MessagesAsync(owner, project));
        Assert.Equal(2, receiver.Requests.Count);
    }

    [Fact]
    public async Task The_trim_leaves_an_overdue_message_whose_try_is_in_flight_to_that_try()
    {
        // Covers AC-5: only an overdue message nothing is sending ends internal.
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        receiver.Next(500);
        receiver.Next(200, delay: TimeSpan.FromSeconds(4));
        await client.InsertAsync(key, project, "posts", new { title = "overdue" });
        await host.DeliverWebhooksAsync(owner);
        await ExecuteAsync(owner, "UPDATE webhooks.messages SET next_attempt_at = now() - interval '2 hours'", Cancel);
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() WHERE kind = 'webhooks.deliver' AND state = 'queued'", Cancel);

        var sending = host.DeliverWebhooksAsync(owner);
        await ReceivedAsync(receiver, 2, sending);
        await TrimAsync(host);
        Assert.Equal(["retrying http_status 500"], await MessagesAsync(owner, project));
        await sending;

        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
        Assert.Equal(["1 first failed http_status 500", "2 retry succeeded - 200"], await AttemptsAsync(owner, project));

        // A lane that died mid send: its mark has run out, so the message ends.
        await ExecuteAsync(owner, """
            UPDATE webhooks.messages SET status = 'retrying', next_trigger = 'retry', completed_at = NULL,
                next_attempt_at = now() - interval '2 hours', sending_until = now() - interval '1 second'
            """, Cancel);
        await TrimAsync(host);
        Assert.Equal("failed internal", await ScalarAsync<string>(owner, "SELECT status || ' ' || error FROM webhooks.messages", Cancel));
    }

    [Fact]
    public async Task A_try_is_logged_with_the_url_it_was_sent_to_when_the_url_changes_meanwhile()
    {
        // Covers AC-6: request_url is the endpoint's URL at send.
        var (host, owner, admin) = await StartAsync(null);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var webhook = (await client.CreateWebhookAsync(admin, project, receiver.Url("/old"), Posts)).GetProperty("id").GetString()!;
        receiver.Next(200, delay: TimeSpan.FromSeconds(3));
        await client.InsertAsync(key, project, "posts", new { title = "moved" });

        var sending = host.DeliverWebhooksAsync(owner);
        await ReceivedAsync(receiver, 1, sending);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{webhook}", admin, project, new { url = receiver.Url("/new") }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.attempts", Cancel));
        await sending;

        Assert.StartsWith("POST /old ", Assert.Single(receiver.Requests).RequestLine, StringComparison.Ordinal);
        Assert.Equal([receiver.Url("/old")], await ColumnAsync(owner, "SELECT request_url FROM webhooks.attempts", Cancel));
    }

    private static async Task ReceivedAsync(WebhookReceiver receiver, int count, Task sending)
    {
        for (var i = 0; receiver.Requests.Count < count; i++)
        {
            Assert.True(i < 400 && !sending.IsCompleted, $"The receiver never got request {count}.");
            await Task.Delay(25, Cancel);
        }
    }

    private static async Task TrimAsync(OrvanoAppFactory host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<TrimMessagesJob>(scope.ServiceProvider).HandleAsync(null!, Cancel);
    }

    private static async Task<string> MessageIdAsync(HttpClient client, TestSession admin, string project, string webhookId, Func<JsonElement, bool> pick)
    {
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{webhookId}/messages", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        return list.GetProperty("data").EnumerateArray().First(pick).GetProperty("id").GetString()!;
    }

    private static Dictionary<string, string> Headers(JsonElement list) =>
        list.EnumerateArray().ToDictionary(h => h.GetProperty("name").GetString()!, h => h.GetProperty("value").GetString()!, StringComparer.Ordinal);

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(
        ManualClock? clock, IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? configure = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IWebhookJitter>(new FixedJitter()));
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }

            configure?.Invoke(services);
        });

    private sealed class FixedJitter : IWebhookJitter
    {
        public double Next() => 1.0;
    }

    private sealed class SwitchableDns(IPAddress answer) : IOutboundDns
    {
        public IPAddress Answer { get; set; } = answer;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(new[] { Answer });
    }
}
