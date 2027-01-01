using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.WebhookTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A webhook end to end: a matching event becomes one signed request (spec 0057, AC-1, AC-9 to AC-12, AC-15).</summary>
public sealed class WebhookDeliveryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_matching_row_event_reaches_the_receiver_signed_with_the_realtime_server_body()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        await host.StartRealtimeAsync();
        var project = await client.CreateProjectIdAsync(admin, "Posts", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite, ApiScopes.RealtimeRead]);
        await client.MigrateAsync(admin, project, [.. Table("posts", ("title", "text")), .. Table("drafts", ("title", "text"))]);
        await using var receiver = new WebhookReceiver();

        var created = await client.CreateWebhookAsync(admin, project, receiver.Url("/hook?token=abc"), ["db.default.posts.*"], description: "Posts");
        Assert.Matches("^whk_[0-9a-hjkmnp-tv-z]{26}$", created.GetProperty("id").GetString());
        var secret = created.GetProperty("secret").GetString()!;
        Assert.Matches("^whsec_[A-Za-z0-9+/]{43}=$", secret);
        Assert.Equal(["db.default.posts.*"], created.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
        Assert.True(created.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("last_delivery").ValueKind);

        // A server key's socket sees the same event, the body webhooks must send.
        var (socket, _) = await host.SignedInAsync(project, key);
        await using var _s = socket;
        await socket.SubscribeAsync("posts", "db.default.posts");

        var row = await client.InsertAsync(key, project, "posts", new { title = "Hello" });
        await client.InsertAsync(key, project, "drafts", new { title = "Not this one" });
        await host.DeliverAsync();
        var (_, realtime) = await socket.ExpectEventAsync();
        // Tracing is on in the real host: under a listener and an open activity, no trace header may leave (AC-10).
        using (var listener = new ActivityListener { ShouldListenTo = _ => true, Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded })
        {
            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource("Orvano.Tests.Webhooks");
            using var outer = source.StartActivity("deliver");
            Assert.NotNull(outer);
            await host.DeliverWebhooksAsync(owner);
        }

        var request = Assert.Single(receiver.Requests);
        Assert.Equal(["connection", "content-length", "content-type", "host", "user-agent", "webhook-id", "webhook-signature", "webhook-timestamp"],
            request.Headers.Select(h => h.Name.ToLowerInvariant()).Order(StringComparer.Ordinal));
        Assert.Equal("POST /hook?token=abc HTTP/1.1", request.RequestLine);
        Assert.Matches("^msg_[0-9a-hjkmnp-tv-z]{26}$", request.Header("webhook-id"));
        Assert.InRange(long.Parse(request.Header("webhook-timestamp")!, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
        Assert.True(request.Verifies(secret));
        Assert.Equal("application/json", request.Header("content-type"));
        Assert.Equal("Orvano-Webhooks/1", request.Header("user-agent"));
        Assert.Equal("close", request.Header("connection"));
        Assert.Null(request.Header("accept-encoding"));
        Assert.Null(request.Header("expect"));
        Assert.Null(request.Header("transfer-encoding"));
        Assert.Equal(request.Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), request.Header("content-length"));

        Assert.Equal(realtime.GetRawText(), request.Json.GetRawText());
        Assert.Equal("db.row.created", request.Json.GetProperty("type").GetString());
        Assert.Equal("db.default.posts.created", request.Json.GetProperty("topic").GetString());
        Assert.Equal(row.GetProperty("id").GetString(), request.Json.GetProperty("data").GetProperty("row").GetProperty("id").GetString());

        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{created.GetProperty("id").GetString()}", admin, project), Cancel),
            HttpStatusCode.OK, Cancel);
        var last = read.GetProperty("last_delivery");
        Assert.Equal(request.Header("webhook-id"), last.GetProperty("id").GetString());
        Assert.Equal("succeeded", last.GetProperty("status").GetString());
        Assert.Equal(200, last.GetProperty("response_status").GetInt32());
        Assert.False(read.TryGetProperty("secret", out _));

        // The event and audit row hold the URL with its query redacted, never the secret.
        var payload = await ScalarAsync<string>(owner, "SELECT payload::text FROM core.events WHERE type = 'webhook.created'", Cancel);
        Assert.Contains("/hook?redacted", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", payload, StringComparison.Ordinal);
        var diff = await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'webhook.created'", Cancel);
        Assert.Contains("/hook?redacted", diff, StringComparison.Ordinal);
        Assert.DoesNotContain(secret[6..], diff, StringComparison.Ordinal);
    }

    private static readonly string[] Posts = ["db.default.posts.*"];

    private static readonly object[] PostsTable = Table("posts", ("title", "text"));

    /// <summary>A host whose DNS answers <paramref name="answers"/> for every name, with the guard settings given.</summary>
    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithDnsAsync(Dictionary<string, string>? settings, params string[] answers) =>
        await StartAsync(postgres, Cancel, settings, services =>
            services.Replace(ServiceDescriptor.Singleton<IOutboundDns>(new FixedDns([.. answers.Select(IPAddress.Parse)]))));

    private sealed class FixedDns(IPAddress[] answers) : IOutboundDns
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(answers);
    }

    [Fact]
    public async Task A_failed_answer_and_a_timeout_wait_for_a_retry_and_a_redirect_fails_at_once()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:Timeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await using var elsewhere = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);

        receiver.Next(500);
        await client.InsertAsync(key, project, "posts", new { title = "one" });
        await host.DeliverWebhooksAsync(owner);
        receiver.Next(302, location: elsewhere.Url());
        await client.InsertAsync(key, project, "posts", new { title = "two" });
        await host.DeliverWebhooksAsync(owner);
        receiver.Next(200, delay: TimeSpan.FromSeconds(3));
        await client.InsertAsync(key, project, "posts", new { title = "three" });
        await host.DeliverWebhooksAsync(owner);

        // Spec 0058, AC-1: 500 and a timeout are retried later; a redirect is never followed and never retried.
        Assert.Equal(["retrying http_status 500", "failed redirect 302", "retrying timeout -"], await MessagesAsync(owner, project));
        Assert.Equal(3, receiver.Requests.Count);
        Assert.Empty(elsewhere.Requests);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'webhooks.deliver' AND state <> 'succeeded' AND run_at <= now()", Cancel));
        Assert.True(await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'webhooks.deliver' AND state = 'queued' AND run_at > now()", Cancel) >= 1);
    }

    [Fact]
    public async Task A_name_that_resolves_to_a_private_address_at_send_time_is_refused_before_any_byte()
    {
        var (host, owner, admin) = await StartWithDnsAsync(new Dictionary<string, string> { ["Webhooks:AllowPrivateRanges"] = "192.168.99.0/24" }, "8.8.8.8", "127.0.0.1");
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();

        // The name passes at create (no lookup there); at send it answers a loopback address beside a public one.
        await client.CreateWebhookAsync(admin, project, $"http://hooks.example.com:{receiver.Port}/hook", Posts);
        await client.InsertAsync(key, project, "posts", new { title = "secret" });
        await host.DeliverWebhooksAsync(owner);

        Assert.Equal(["failed address_not_allowed -"], await MessagesAsync(owner, project));
        Assert.Empty(receiver.Requests);
    }

    // covers: spec 0101 AC-3, AC-11
    [Fact]
    public async Task No_webhook_and_no_project_smtp_server_reaches_this_servers_own_public_address()
    {
        // Every name answers the same public address, the instance's own name included.
        var (host, owner, admin) = await StartWithDnsAsync(new Dictionary<string, string>
        {
            ["Webhooks:AllowPrivateRanges"] = "",
            ["Outbound:OwnAddresses"] = "",
            ["Email:Smtp:AllowPrivateHosts"] = "false",
        }, "198.51.101.7");
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/hook", Posts);
        await client.InsertAsync(key, project, "posts", new { title = "round trip" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(["failed address_not_allowed -"], await MessagesAsync(owner, project));

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project,
            new { host = "mail.example.com", port = 2525, security = "starttls", from_address = "a@example.com" }), Cancel), HttpStatusCode.OK, Cancel);
        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/project_smtp/test", admin, project, new { }), Cancel),
            HttpStatusCode.BadGateway, "email.send_failed");
        Assert.Contains("this server itself", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_connector_reaches_the_address_it_checked_not_a_second_lookup()
    {
        // Loopback is allowed here (the test default), so the checked answer is used as is.
        var (host, owner, admin) = await StartWithDnsAsync(null, "127.0.0.1");
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, $"http://receiver.example.com:{receiver.Port}/hook", Posts);
        await client.InsertAsync(key, project, "posts", new { title = "hello" });
        await host.DeliverWebhooksAsync(owner);

        var request = Assert.Single(receiver.Requests);
        Assert.Equal($"receiver.example.com:{receiver.Port}", request.Header("host"));
        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
    }

    [Fact]
    public async Task Only_the_projects_own_enabled_endpoints_made_before_the_event_get_a_message()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.PostsProjectAsync(admin, "Mine");
        var (other, otherKey) = await client.PostsProjectAsync(admin, "Theirs");
        await using var receiver = new WebhookReceiver();
        await using var otherReceiver = new WebhookReceiver();
        var mine = (await client.CreateWebhookAsync(admin, project, receiver.Url(), ["*"])).GetProperty("id").GetString()!;
        await client.CreateWebhookAsync(admin, project, receiver.Url("/off"), ["*"], enabled: false);
        await client.CreateWebhookAsync(admin, other, otherReceiver.Url(), ["*"]);

        await client.InsertAsync(key, project, "posts", new { title = "mine" });
        await host.Relay().RelayOnceAsync(Cancel);

        // An endpoint made after the event does not get it.
        await client.CreateWebhookAsync(admin, project, receiver.Url("/late"), ["*"]);
        await host.DeliverWebhooksAsync(owner);

        var request = Assert.Single(receiver.Requests);
        Assert.Equal("POST /hook HTTP/1.1", request.RequestLine);
        Assert.Equal("mine", request.Json.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        Assert.Empty(otherReceiver.Requests);

        await client.InsertAsync(otherKey, other, "posts", new { title = "theirs" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal("theirs", Assert.Single(otherReceiver.Requests).Json.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        Assert.Single(receiver.Requests);

        // Turned off with a message pending: the message is canceled, never sent.
        await client.InsertAsync(key, project, "posts", new { title = "pending" });
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{mine}", admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        await host.DeliverWebhooksAsync(owner);
        Assert.Single(receiver.Requests, r => r.RequestLine.StartsWith("POST /hook ", StringComparison.Ordinal));
        Assert.Equal("pending", Assert.Single(receiver.Requests, r => r.RequestLine.StartsWith("POST /late ", StringComparison.Ordinal))
            .Json.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        Assert.Contains("canceled endpoint_disabled -", await MessagesAsync(owner, project));
    }

    [Fact]
    public async Task Past_the_pending_cap_a_message_fails_as_backlog_and_a_large_row_is_truncated()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:MaxPendingPerEndpoint"] = "10", ["Webhooks:MaxBodyBytes"] = "65536" });
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);

        for (var i = 0; i < 11; i++)
        {
            await client.InsertAsync(key, project, "posts", new { title = $"post {i}" });
        }

        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
        var states = await MessagesAsync(owner, project);
        Assert.Equal(10, states.Count(s => s == "pending - -"));
        Assert.Equal("failed backlog -", states[^1]);
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(10, receiver.Requests.Count);

        var big = await client.InsertAsync(key, project, "posts", new { title = new string('x', 70_000) });
        await host.DeliverWebhooksAsync(owner);
        var truncated = receiver.Requests.Last().Json;
        Assert.True(truncated.GetProperty("truncated").GetBoolean());
        Assert.Equal(big.GetProperty("id").GetString(), truncated.GetProperty("data").GetProperty("row").GetProperty("id").GetString());
        Assert.InRange(receiver.Requests.Last().Body.Length, 1, 65_536);
    }

    [Fact]
    public async Task After_a_rotation_deliveries_carry_both_signatures_until_the_grace_ends()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var created = await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        var id = created.GetProperty("id").GetString()!;
        var old = created.GetProperty("secret").GetString()!;
        var rotated = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 3600 }), Cancel),
            HttpStatusCode.OK, Cancel);
        var fresh = rotated.GetProperty("secret").GetString()!;

        await client.InsertAsync(key, project, "posts", new { title = "both" });
        await host.DeliverWebhooksAsync(owner);
        var both = receiver.Requests.Last();
        Assert.Equal(2, both.Header("webhook-signature")!.Split(' ').Length);
        Assert.True(both.Verifies(fresh));
        Assert.True(both.Verifies(old));

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 0 }), Cancel), HttpStatusCode.OK, Cancel);
        var newest = (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 0 }), Cancel),
            HttpStatusCode.OK, Cancel)).GetProperty("secret").GetString()!;
        await client.InsertAsync(key, project, "posts", new { title = "one" });
        await host.DeliverWebhooksAsync(owner);
        var one = receiver.Requests.Last();
        Assert.Single(one.Header("webhook-signature")!.Split(' '));
        Assert.True(one.Verifies(newest));
        Assert.False(one.Verifies(fresh));
    }

    [Fact]
    public async Task Deleting_the_endpoint_or_the_project_removes_its_messages_and_the_trim_ends_stale_ones()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.RowsProjectAsync(admin, PostsTable);
        await using var receiver = new WebhookReceiver();
        var first = (await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts)).GetProperty("id").GetString()!;
        await client.CreateWebhookAsync(admin, project, receiver.Url("/two"), Posts);
        await client.InsertAsync(key, project, "posts", new { title = "a" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/webhooks/{first}", admin, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages", Cancel));

        // An open message whose next try is overdue by over an hour ends failed internal; one final past the retention goes.
        await ExecuteAsync(owner, "UPDATE webhooks.messages SET status = 'pending', completed_at = NULL, response_status = NULL, next_trigger = 'first', next_attempt_at = now() - interval '2 hours'", Cancel);
        await host.EnqueueJobAsync(WebhookJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(["failed internal -"], await MessagesAsync(owner, project));
        await ExecuteAsync(owner, "UPDATE webhooks.messages SET created_at = now() - interval '8 days', completed_at = now() - interval '8 days'", Cancel);
        await host.EnqueueJobAsync(WebhookJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages", Cancel));

        await client.InsertAsync(key, project, "posts", new { title = "b" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.messages", Cancel));
    }
}
