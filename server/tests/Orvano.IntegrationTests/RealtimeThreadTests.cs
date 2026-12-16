using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.PermissionTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0042: a guest socket subscribes to a table and receives a row a user creates through the Rows API.</summary>
public sealed class RealtimeThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-2, AC-3, AC-6, AC-17
    [Fact]
    public async Task A_guest_receives_a_created_row_it_may_read()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]));
        await host.StartRealtimeAsync();

        await using var socket = await host.ConnectAsync(project);
        Assert.Equal("orvano.v1", socket.SubProtocol);
        await socket.SendAsync(new { type = "auth" });
        var ready = await socket.ExpectAsync("ready");
        Assert.Equal("guest", ready.GetProperty("caller").GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, ready.GetProperty("expires_at").ValueKind);
        await socket.SubscribeAsync("s1", "db.default.notes");

        var a = await client.SignedInUserAsync(key, project, Cancel);
        var created = await client.InsertAsync(a.AccessToken, project, "notes", new { title = "hello" });
        await host.DeliverAsync();

        var (subscriptions, message) = await socket.ExpectEventAsync();
        Assert.Equal(["s1"], subscriptions);
        Assert.Equal("db.row.created", message.GetProperty("type").GetString());
        Assert.Equal("db.default.notes.created", message.GetProperty("topic").GetString());
        Assert.StartsWith("evt_", message.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("notes", message.GetProperty("data").GetProperty("table").GetString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(created.GetRawText()), JsonNode.Parse(message.GetProperty("data").GetProperty("row").GetRawText())));
        Assert.False(message.TryGetProperty("truncated", out _));
        await socket.ExpectNothingAsync();
    }

    // covers: AC-1, AC-15
    [Fact]
    public async Task The_upgrade_is_checked_before_any_socket()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Upgrade", Cancel);

        var plain = await client.GetAsync(new Uri($"/v1/realtime?project={project}", UriKind.Relative), Cancel);
        await ProblemAsync(plain, (HttpStatusCode)426, "realtime.upgrade_required");
        Assert.Equal("websocket", plain.Headers.Upgrade.ToString());
    }
}
