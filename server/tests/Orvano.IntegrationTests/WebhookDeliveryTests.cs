using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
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

        var created = await client.CreateWebhookAsync(admin, project, receiver.Url("/hook?token=abc"), ["db.posts.*"], description: "Posts");
        Assert.Matches("^whk_[0-9a-hjkmnp-tv-z]{26}$", created.GetProperty("id").GetString());
        var secret = created.GetProperty("secret").GetString()!;
        Assert.Matches("^whsec_[A-Za-z0-9+/]{43}=$", secret);
        Assert.Equal(["db.posts.*"], created.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
        Assert.True(created.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("last_delivery").ValueKind);

        // A server key's socket sees the same event, the body webhooks must send.
        var (socket, _) = await host.SignedInAsync(project, key);
        await using var _s = socket;
        await socket.SubscribeAsync("posts", "db.posts");

        var row = await client.InsertAsync(key, project, "posts", new { title = "Hello" });
        await client.InsertAsync(key, project, "drafts", new { title = "Not this one" });
        await host.DeliverAsync();
        var (_, realtime) = await socket.ExpectEventAsync();
        await host.DeliverWebhooksAsync(owner);

        var request = Assert.Single(receiver.Requests);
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
        Assert.Equal("db.posts.created", request.Json.GetProperty("topic").GetString());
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
}
