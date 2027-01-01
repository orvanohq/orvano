using System.Net.WebSockets;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0042, AC-3 to AC-5, AC-10 and AC-15: what each message answers, and the fair use limits.</summary>
public sealed class RealtimeProtocolTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Staff = ["staff"];

    // covers: spec 0101 AC-10
    [Fact]
    public async Task A_table_whose_rules_never_match_the_caller_answers_like_one_that_does_not_exist()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["label:staff"], create: ["users"]));
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead]);
        await host.StartRealtimeAsync();

        foreach (var token in new[] { user.AccessToken, null })
        {
            var (socket, _) = await host.SignedInAsync(project, token);
            await using (socket)
            {
                foreach (var row in new[] { "", $".{Guid.CreateVersion7()}" })
                {
                    await socket.SendAsync(new { type = "subscribe", id = "s", channel = "db.default.notes" + row });
                    var hidden = await socket.ExpectErrorAsync("realtime.channel_not_found");
                    await socket.SendAsync(new { type = "subscribe", id = "s", channel = "db.default.absent" + row });
                    var absent = await socket.ExpectErrorAsync("realtime.channel_not_found");
                    Assert.Equal(absent.GetRawText().Replace("absent", "notes", StringComparison.Ordinal), hidden.GetRawText());
                }
            }
        }

        // The label opens it, and a server key reads past the rules.
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, user.UserId, new { labels = Staff }, Cancel)).StatusCode);
        foreach (var token in new[] { user.AccessToken, watcherKey })
        {
            var (socket, _) = await host.SignedInAsync(project, token);
            await using (socket)
            {
                await socket.SubscribeAsync("s", "db.default.notes");
            }
        }
    }

    // covers: AC-3, AC-4, AC-5, AC-10
    [Fact]
    public async Task Each_bad_subscribe_answers_its_code_and_keeps_the_connection()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await client.MigrateAsync(admin, project, CreateTable("secrets"), AddColumn("secrets", "body", "text"));
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, realtimeOnly) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead]);
        await host.StartRealtimeAsync();

        var (socket, _) = await host.SignedInAsync(project, user.AccessToken);
        await using (socket)
        {
            (object Message, string Code, string? Field)[] cases =
            [
                (new { type = "subscribe", id = "bad id", channel = "db.default.notes" }, "realtime.message_invalid", null),
                (new { type = "subscribe", id = "s", channel = 42 }, "realtime.message_invalid", null),
                (new { type = "subscribe", id = "s", channel = "db.Notes" }, "realtime.channel_invalid", null),
                (new { type = "subscribe", id = "s", channel = "db.default.notes.42" }, "realtime.channel_invalid", null),
                (new { type = "subscribe", id = "s", channel = "presence.lob..by" }, "realtime.channel_invalid", null),
                // Spec 0094, AC-18: the old form names no database and is refused, never read as a database and table.
                (new { type = "subscribe", id = "s", channel = "db.notes" }, "realtime.channel_invalid", null),
                (new { type = "subscribe", id = "s", channel = "db.notes.0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b" }, "realtime.channel_invalid", null),
                (new { type = "subscribe", id = "s", channel = "db.default.nothing" }, "realtime.channel_not_found", null),
                (new { type = "subscribe", id = "s", channel = "db.nowhere.notes" }, "realtime.channel_not_found", null),
                (new { type = "subscribe", id = "s", channel = "db.default.secrets" }, "realtime.channel_not_found", null),
                (new { type = "subscribe", id = "s", channel = "storage.avatars" }, "realtime.channel_not_found", null),
                (new { type = "subscribe", id = "s", channel = "account", filter = new { a = 1 } }, "realtime.filter_invalid", null),
                (new { type = "subscribe", id = "s", channel = "db.default.notes", filter = new { nothing = 1 } }, "realtime.filter_invalid", "nothing"),
                (new { type = "subscribe", id = "s", channel = "db.default.notes", filter = new { title = 1 } }, "realtime.filter_invalid", "title"),
                (new { type = "unsubscribe", id = "nope" }, "realtime.subscription_not_found", null),
                (new { type = "presence" }, "realtime.message_invalid", null),
                (new { type = "anything" }, "realtime.message_invalid", null),
            ];

            foreach (var (message, code, field) in cases)
            {
                await socket.SendAsync(message);
                var error = await socket.ExpectErrorAsync(code);
                if (field is not null)
                {
                    Assert.Equal(field, error.GetProperty("field").GetString());
                }
            }

            await socket.SendTextAsync("{not json");
            await socket.ExpectErrorAsync("realtime.message_invalid");

            await socket.SubscribeAsync("s", "db.default.notes");
            await socket.SendAsync(new { type = "subscribe", id = "s", channel = "db.default.notes" });
            Assert.Equal("s", (await socket.ExpectErrorAsync("realtime.subscription_exists")).GetProperty("id").GetString());
            await socket.SubscribeAsync("me", "account");
            await socket.SendAsync(new { type = "unsubscribe", id = "s" });
            var unsubscribed = await socket.ExpectAsync("unsubscribed");
            Assert.Equal("requested", unsubscribed.GetProperty("reason").GetString());
            await socket.ExpectNothingAsync();
        }

        var (guest, _) = await host.SignedInAsync(project, null);
        await using (guest)
        {
            await guest.SendAsync(new { type = "subscribe", id = "me", channel = "account" });
            await guest.ExpectErrorAsync("realtime.channel_forbidden");
        }

        var (keyed, _) = await host.SignedInAsync(project, realtimeOnly);
        await using (keyed)
        {
            await keyed.SendAsync(new { type = "subscribe", id = "s", channel = "db.default.notes" });
            var error = await keyed.ExpectErrorAsync("realtime.channel_forbidden");
            Assert.Contains("database.read", error.GetProperty("hint").GetString(), StringComparison.Ordinal);
            await keyed.SendAsync(new { type = "subscribe", id = "me", channel = "account" });
            await keyed.ExpectErrorAsync("realtime.channel_forbidden");
        }
    }

    // covers: AC-15
    [Fact]
    public async Task The_limits_close_what_breaks_them()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:MaxSubscriptions"] = "1",
            ["Realtime:MaxMessagesPerWindow"] = "10",
            ["Realtime:MaxRoomSendsPerWindow"] = "10",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await host.StartRealtimeAsync();

        var (limited, _) = await host.SignedInAsync(project, null);
        await using (limited)
        {
            await limited.SubscribeAsync("one", "db.default.notes");
            await limited.SendAsync(new { type = "subscribe", id = "two", channel = "db.default.notes" });
            await limited.ExpectErrorAsync("realtime.subscription_limit");
            // auth, two subscribes and seven pings make ten messages; the eleventh breaks the window.
            for (var i = 0; i < 7; i++)
            {
                await limited.SendAsync(new { type = "ping" });
                await limited.ExpectAsync("pong");
            }

            await limited.SendAsync(new { type = "ping" });
            await limited.ExpectErrorAsync("realtime.rate_limited");
            Assert.Equal(4029, await limited.ExpectCloseAsync());
        }

        var (binary, _) = await host.SignedInAsync(project, null);
        await using (binary)
        {
            await binary.Socket.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, Cancel);
            Assert.Equal(1003, await binary.ExpectCloseAsync());
        }

        var (big, _) = await host.SignedInAsync(project, null);
        await using (big)
        {
            await big.SendTextAsync($$"""{"type":"ping","pad":"{{new string('x', 17 * 1024)}}"}""");
            Assert.Equal(1009, await big.ExpectCloseAsync());
        }

        await using var silent = await host.ConnectAsync(project, protocol: "orvano.v1");
        await silent.SendAsync(new { type = "subscribe", id = "s", channel = "db.default.notes" });
        await silent.ExpectErrorAsync("realtime.auth_required");
        Assert.Equal(4001, await silent.ExpectCloseAsync());
    }

    // covers: AC-15
    [Fact]
    public async Task A_message_of_exactly_the_limit_is_read_however_it_is_fragmented()
    {
        const int Limit = 16 * 1024;
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await host.StartRealtimeAsync();
        var full = System.Text.Encoding.UTF8.GetBytes("""{"type":"ping"}""".PadRight(Limit));

        var (socket, _) = await host.SignedInAsync(project, null);
        await using (socket)
        {
            await socket.Socket.SendAsync(full, WebSocketMessageType.Text, endOfMessage: true, Cancel);
            await socket.ExpectAsync("pong");
            await socket.Socket.SendAsync(full, WebSocketMessageType.Text, endOfMessage: false, Cancel);
            await socket.Socket.SendAsync(Array.Empty<byte>(), WebSocketMessageType.Text, endOfMessage: true, Cancel);
            await socket.ExpectAsync("pong");

            await socket.Socket.SendAsync(full, WebSocketMessageType.Text, endOfMessage: false, Cancel);
            await socket.Socket.SendAsync(" "u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, Cancel);
            Assert.Equal(1009, await socket.ExpectCloseAsync());
        }
    }

    // covers: AC-1
    [Fact]
    public async Task An_upgrade_without_the_subprotocol_is_refused()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => host.ConnectAsync(project, protocol: null));
        Assert.Contains("400", refused.Message, StringComparison.Ordinal);
        var malformed = await Assert.ThrowsAnyAsync<Exception>(() => host.ConnectAsync("prj_nope"));
        Assert.Contains("400", malformed.Message, StringComparison.Ordinal);
        var unknown = await Assert.ThrowsAnyAsync<Exception>(() => host.ConnectAsync(Orvano.Wire.Ids.ProjectId.New().ToString()));
        Assert.Contains("404", unknown.Message, StringComparison.Ordinal);
    }
}
