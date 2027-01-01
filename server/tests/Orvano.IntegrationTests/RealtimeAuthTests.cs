using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0042, AC-2 and AC-12: signing a socket in, the refusals, and renewing with the same caller.</summary>
public sealed class RealtimeAuthTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerNotes = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-2, AC-12
    [Fact]
    public async Task Each_caller_kind_signs_in_and_gets_ready_with_its_type_and_expiry()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, realtimeKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "database.read"]);
        await host.StartRealtimeAsync();

        var (asUser, ready) = await host.SignedInAsync(project, user.AccessToken);
        await using (asUser)
        {
            Assert.Equal("user", ready.GetProperty("caller").GetProperty("type").GetString());
            Assert.Equal(user.UserId, ready.GetProperty("caller").GetProperty("user_id").GetString());
            Assert.Equal(JsonValueKind.String, ready.GetProperty("expires_at").ValueKind);
            var limits = ready.GetProperty("limits");
            Assert.Equal(100, limits.GetProperty("max_subscriptions").GetInt32());
            Assert.Equal(10, limits.GetProperty("window_seconds").GetInt32());
        }

        var (asKey, keyReady) = await host.SignedInAsync(project, realtimeKey);
        await using (asKey)
        {
            Assert.Equal("api_key", keyReady.GetProperty("caller").GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Null, keyReady.GetProperty("caller").GetProperty("user_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, keyReady.GetProperty("expires_at").ValueKind);
        }

        var (asAgent, agentReady) = await host.SignedInAsync(project, agent);
        await using (asAgent)
        {
            Assert.Equal("agent", agentReady.GetProperty("caller").GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.String, agentReady.GetProperty("expires_at").ValueKind);
        }
    }

    // covers: AC-2, AC-12 (a key may live for years; no timer takes that long a wait)
    [Theory]
    [InlineData(90)]
    [InlineData(3_650)]
    public async Task A_key_that_expires_far_in_the_future_signs_in(int days)
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, OwnerNotes);
        var (body, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead], expiresAt: DateTimeOffset.UtcNow.AddDays(days).AddHours(-1));
        await host.StartRealtimeAsync();

        var (socket, ready) = await host.SignedInAsync(project, key);
        await using (socket)
        {
            Assert.Equal(body.GetProperty("expires_at").GetDateTimeOffset(), ready.GetProperty("expires_at").GetDateTimeOffset());
            await socket.ExpectNothingAsync();
        }
    }

    // covers: AC-2
    [Fact]
    public async Task A_refused_auth_sends_its_code_and_closes_with_4001()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var (other, otherKey) = await client.NotesProjectAsync(admin, OwnerNotes, "Other");
        var stranger = await client.SignedInUserAsync(otherKey, other, Cancel);
        await host.StartRealtimeAsync();

        (object First, string Code)[] cases =
        [
            (new { type = "ping" }, "realtime.auth_required"),
            (new { type = "subscribe", id = "s1", channel = "db.default.notes" }, "realtime.auth_required"),
            (new { type = "auth", token = "a.b.c" }, "auth.token_invalid"),
            (new { type = "auth", token = "orl_" + new string('2', 48) }, "auth.token_invalid"),
            (new { type = "auth", token = "something else" }, "auth.token_invalid"),
            (new { type = "auth", token = stranger.AccessToken }, "auth.token_invalid"),
            (new { type = "auth", token = otherKey }, "project.mismatch"),

            // NotesProjectAsync's key holds database scopes but not realtime.read.
            (new { type = "auth", token = key }, "auth.scope_required"),
        ];

        foreach (var (first, code) in cases)
        {
            await using var socket = await host.ConnectAsync(project);
            await socket.SendAsync(first);
            await socket.ExpectErrorAsync(code);
            Assert.Equal(4001, await socket.ExpectCloseAsync());
        }

        await host.WaitForConnectionsAsync(0);
    }

    // covers: AC-12
    [Fact]
    public async Task A_renew_keeps_the_subscriptions_but_another_caller_closes_with_4003()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (socket, _) = await host.SignedInAsync(project, a.AccessToken);
        await using (socket)
        {
            await socket.SubscribeAsync("notes", "db.default.notes");
            var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, a.RefreshToken), Cancel), System.Net.HttpStatusCode.OK, Cancel);
            await socket.SendAsync(new { type = "auth", token = refreshed.GetProperty("access_token").GetString() });
            await socket.ExpectAsync("ready");

            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "still here" });
            await host.DeliverAsync();
            var (ids, _) = await socket.ExpectEventAsync();
            Assert.Equal(["notes"], ids);

            await socket.SendAsync(new { type = "auth", token = b.AccessToken });
            await socket.ExpectErrorAsync("realtime.identity_changed");
            Assert.Equal(4003, await socket.ExpectCloseAsync());
        }

        var (guest, _) = await host.SignedInAsync(project, null);
        await using (guest)
        {
            await guest.SendAsync(new { type = "auth", token = a.AccessToken });
            await guest.ExpectErrorAsync("realtime.identity_changed");
            Assert.Equal(4003, await guest.ExpectCloseAsync());
        }
    }
}
