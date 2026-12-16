using System.Net;
using System.Net.Sockets;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;
using static Orvano.IntegrationTests.WebhookTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The webhook cases a Beta, security critical feature needs beyond the happy paths (spec 0057): the limit under a
/// race, callers that may never manage webhooks, failures with no usable answer, at least once replays, and the
/// secret never resting anywhere but sealed.
/// </summary>
public sealed class WebhookSecurityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Hook = "https://hooks.example.com/orvano";

    private static readonly string[] All = ["*"];
    private static readonly string[] Posts = ["db.default.posts.*"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-3 (two creates racing at the limit never both succeed)
    [Fact]
    public async Task Two_creates_racing_for_the_last_place_end_with_one_webhook_and_one_limit_refusal()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:MaxPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Race", Cancel);
        await client.CreateWebhookAsync(admin, project, $"{Hook}/first", All);

        var answers = await Task.WhenAll(
            client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = $"{Hook}/a", events = All }), Cancel),
            client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = $"{Hook}/b", events = All }), Cancel));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        await ProblemAsync(answers.Single(a => a.StatusCode == HttpStatusCode.Conflict), HttpStatusCode.Conflict, "webhook.limit_reached");
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, list.GetProperty("data").GetArrayLength());
    }

    // covers: AC-18 (keys and users get 403 auth.forbidden on every webhook operation)
    [Fact]
    public async Task A_key_and_a_user_are_refused_on_every_webhook_operation()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var id = (await client.CreateWebhookAsync(admin, project, Hook, All)).GetProperty("id").GetString()!;

        (HttpMethod Method, string Path, object? Body)[] operations =
        [
            (HttpMethod.Get, "/v1/webhooks", null),
            (HttpMethod.Post, "/v1/webhooks", new { url = $"{Hook}/x", events = All }),
            (HttpMethod.Get, "/v1/webhooks/event_types", null),
            (HttpMethod.Get, $"/v1/webhooks/{id}", null),
            (HttpMethod.Patch, $"/v1/webhooks/{id}", new { enabled = false }),
            (HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", new { }),
            (HttpMethod.Delete, $"/v1/webhooks/{id}", null),
        ];
        foreach (var (method, path, body) in operations)
        {
            await ProblemAsync(await client.SendAsync(WithKey(method, path, key, project, body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            await ProblemAsync(await client.SendAsync(WithUser(method, path, user.AccessToken, project, body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        var still = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(still.GetProperty("enabled").GetBoolean());
    }

    // covers: AC-12 (connect_failed), AC-15 (headers capped at 64 KiB: a flood is a failure, never a success)
    [Fact]
    public async Task A_closed_port_and_a_header_flood_leave_the_message_retrying()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.PostsProjectAsync(admin, "Failures");

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var dead = (await client.CreateWebhookAsync(admin, project, $"http://127.0.0.1:{port}/hook", Posts)).GetProperty("id").GetString()!;
        await client.InsertAsync(key, project, "posts", new { title = "nobody home" });
        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(["retrying connect_failed -"], await MessagesAsync(owner, project));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/webhooks/{dead}", admin, project), Cancel)).StatusCode);

        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);
        receiver.Next(200, headerBytes: 70_000);
        await client.InsertAsync(key, project, "posts", new { title = "flood" });
        await host.DeliverWebhooksAsync(owner);

        Assert.Single(receiver.Requests);
        Assert.Equal(["retrying http_status -"], await MessagesAsync(owner, project));
    }

    // covers: AC-9 (the consumer is safe to repeat: one message per endpoint and event), AC-12 (a job run again sends the same webhook-id and body)
    [Fact]
    public async Task Replaying_the_consumer_and_the_job_keeps_one_message_with_one_id_and_body()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.PostsProjectAsync(admin, "Replay");
        await using var receiver = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, receiver.Url(), Posts);

        await client.InsertAsync(key, project, "posts", new { title = "once" });
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'webhooks.deliver'", Cancel));

        // A lost lease or a crash after the send: the same job runs twice.
        await ScalarAsync<int>(owner, """
            INSERT INTO core.jobs (id, kind, payload, organization_id, project_id, state, run_at, attempts, created_at)
            SELECT gen_random_uuid(), kind, payload, organization_id, project_id, 'queued', run_at, 0, created_at FROM core.jobs WHERE kind = 'webhooks.deliver'
            RETURNING 1
            """, Cancel);
        await host.DeliverWebhooksAsync(owner);
        Assert.NotEmpty(receiver.Requests);
        Assert.Single(receiver.Requests.Select(r => r.Header("webhook-id")).Distinct());
        Assert.Single(receiver.Requests.Select(r => Convert.ToBase64String(r.Body)).Distinct());
        var sent = receiver.Requests.Count;

        // The consumer reads the same events again from the start of the log.
        await ScalarAsync<int>(owner, "UPDATE core.event_cursors SET position = 0 WHERE consumer = 'webhooks' RETURNING 1", Cancel);
        await host.DeliverWebhooksAsync(owner);

        Assert.Equal(["succeeded - 200"], await MessagesAsync(owner, project));
        Assert.Equal(sent, receiver.Requests.Count);
    }

    // covers: AC-16 (the secret is stored only sealed; never in an event, audit row, job, idempotency record, list, get or log line), AC-26
    [Fact]
    public async Task The_secret_rests_nowhere_but_sealed()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        var (project, key) = await client.PostsProjectAsync(admin, "Secrets");
        await using var receiver = new WebhookReceiver();

        var create = InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = receiver.Url(), events = Posts });
        create.Headers.Add(ApiHeaders.IdempotencyKey, "secret-create");
        var created = await JsonAsync(await client.SendAsync(create, Cancel), HttpStatusCode.Created, Cancel);
        var id = created.GetProperty("id").GetString()!;
        var rotate = InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 3600 });
        rotate.Headers.Add(ApiHeaders.IdempotencyKey, "secret-rotate");
        var rotated = await JsonAsync(await client.SendAsync(rotate, Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { description = "Rotated" }), Cancel), HttpStatusCode.OK, Cancel);
        await client.InsertAsync(key, project, "posts", new { title = "signed" });
        await host.DeliverWebhooksAsync(owner);

        var request = Assert.Single(receiver.Requests);
        string[] secrets = [created.GetProperty("secret").GetString()!, rotated.GetProperty("secret").GetString()!];
        Assert.True(request.Verifies(secrets[0]));
        Assert.True(request.Verifies(secrets[1]));

        // Both the whsec_ form and the bare base64 key bytes.
        string[] needles = [.. secrets, .. secrets.Select(s => s["whsec_".Length..])];
        string[] tables = ["core.outbox_events", "core.events", "core.audit_events", "core.jobs", "core.dead_events", "core.idempotency_keys", "webhooks.endpoints", "webhooks.messages"];
        foreach (var table in tables)
        {
            foreach (var needle in needles)
            {
                Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} t WHERE t::text LIKE '%' || $1 || '%'", Cancel, needle));
            }
        }

        var list = await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks", admin, project), Cancel);
        var get = await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), Cancel);
        var texts = new[] { await list.Content.ReadAsStringAsync(Cancel), await get.Content.ReadAsStringAsync(Cancel), host.Logs.AllText };
        Assert.All(texts, text => Assert.DoesNotContain("whsec_", text, StringComparison.Ordinal));
        Assert.All(texts, text => Assert.All(needles, needle => Assert.DoesNotContain(needle, text, StringComparison.Ordinal)));

        // A replay of a create or rotate holds no secret: the first answer was never stored.
        var again = InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 3600 });
        again.Headers.Add(ApiHeaders.IdempotencyKey, "secret-rotate");
        var replay = await ProblemAsync(await client.SendAsync(again, Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.DoesNotContain("whsec_", replay.GetRawText(), StringComparison.Ordinal);
    }
}
