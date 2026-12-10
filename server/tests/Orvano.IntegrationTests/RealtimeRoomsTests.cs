using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0044 over real sockets: presence, broadcast, the default rule, cleanup, limits and isolation.</summary>
public sealed class RealtimeRoomsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly int[] One = [1];
    private static readonly string[] Owner = ["owner"];
    private static readonly string[] AnyOne = ["any"];
    private static readonly string[] Staff = ["staff"];
    private static readonly string[] StaffLabel = ["label:staff"];
    private static readonly string[] LeadLabel = ["label:lead"];

    // covers: AC-1, AC-3, AC-4, AC-5
    [Fact]
    public async Task Two_users_share_presence_and_broadcast_and_a_closed_socket_leaves()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var c = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, ready) = await host.SignedInAsync(project, a.AccessToken);
        var limits = ready.GetProperty("limits");
        Assert.Equal(1024, limits.GetProperty("max_presence_state_bytes").GetInt32());
        Assert.Equal(8192, limits.GetProperty("max_broadcast_bytes").GetInt32());
        Assert.Equal(50, limits.GetProperty("max_room_sends_per_window").GetInt32());
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asA)
        {
            foreach (var socket in new[] { asA, asB })
            {
                await socket.SubscribeAsync("bc", "broadcast.doc.1");
                await socket.SubscribeAsync("pr", "presence.doc.1");
                Assert.Empty(Members(await socket.ExpectPresenceAsync("sync", "pr")));
            }

            await asA.SendAsync(new { type = "presence", id = "pr", state = new { name = "A" } });
            var joinA = Assert.Single(Members(await asA.ExpectPresenceAsync("join", "pr")));
            Assert.True(joinA.GetProperty("self").GetBoolean());
            Assert.Equal("user", joinA.GetProperty("caller").GetProperty("type").GetString());
            Assert.Equal(a.UserId, joinA.GetProperty("caller").GetProperty("user_id").GetString());
            var seenByB = Assert.Single(Members(await asB.ExpectPresenceAsync("join", "pr")));
            Assert.False(seenByB.TryGetProperty("self", out _));
            Assert.Equal("A", seenByB.GetProperty("state").GetProperty("name").GetString());
            var keyA = joinA.GetProperty("key").GetString();
            Assert.Equal(keyA, seenByB.GetProperty("key").GetString());

            await asB.SendAsync(new { type = "presence", id = "pr", state = new { name = "B" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");

            await asA.SendAsync(new { type = "presence", id = "pr", state = new { name = "A2" } });
            var updated = Assert.Single(Members(await asB.ExpectPresenceAsync("update", "pr")));
            Assert.Equal(keyA, updated.GetProperty("key").GetString());
            Assert.Equal("A2", updated.GetProperty("state").GetProperty("name").GetString());
            await asA.ExpectPresenceAsync("update", "pr");

            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "cursor", payload = new { x = 5 } });
            var broadcast = await asB.ExpectAsync("broadcast");
            Assert.Equal("bc", broadcast.GetProperty("id").GetString());
            Assert.Equal("doc.1", broadcast.GetProperty("room").GetString());
            Assert.Equal("cursor", broadcast.GetProperty("event").GetString());
            Assert.Equal(5, broadcast.GetProperty("payload").GetProperty("x").GetInt32());
            Assert.Equal(a.UserId, broadcast.GetProperty("from").GetProperty("user_id").GetString());
            await asA.ExpectNothingAsync();

            // A broadcast with no payload goes on as null.
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "ping" });
            Assert.Equal(JsonValueKind.Null, (await asB.ExpectAsync("broadcast")).GetProperty("payload").ValueKind);

            // B's socket goes away: A gets B's leave with its last state.
            await asB.DisposeAsync();
            var left = Assert.Single(Members(await asA.ExpectPresenceAsync("leave", "pr")));
            Assert.Equal(b.UserId, left.GetProperty("caller").GetProperty("user_id").GetString());
            Assert.Equal("B", left.GetProperty("state").GetProperty("name").GetString());

            var (asC, _) = await host.SignedInAsync(project, c.AccessToken);
            await using (asC)
            {
                await asC.SubscribeAsync("pr", "presence.doc.1");
                var member = Assert.Single(Members(await asC.ExpectPresenceAsync("sync", "pr")));
                Assert.Equal(keyA, member.GetProperty("key").GetString());
                Assert.False(member.TryGetProperty("self", out _));

                // Untrack: leave to every subscriber; a second untrack does nothing.
                await asA.SendAsync(new { type = "presence", id = "pr", state = (object?)null });
                await asC.ExpectPresenceAsync("leave", "pr");
                await asA.ExpectPresenceAsync("leave", "pr");
                await asA.SendAsync(new { type = "presence", id = "pr" });
                await asA.ExpectNothingAsync();
                await asC.ExpectNothingAsync();
            }
        }
    }

    // covers: AC-1, AC-6
    [Fact]
    public async Task Room_messages_are_checked_in_order_and_a_second_subscription_to_a_room_is_refused()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        await using (asA)
        {
            foreach (var bad in new[] { "presence.", "presence.a..b", "broadcast.a b", "presence." + new string('a', 65), "broadcast.a.b.c.d.e.f.g.h.i" })
            {
                await asA.SendAsync(new { type = "subscribe", id = "x", channel = bad });
                await asA.ExpectErrorAsync("realtime.channel_invalid");
            }

            await asA.SendAsync(new { type = "subscribe", id = "f", channel = "presence.lobby", filter = new { a = 1 } });
            await asA.ExpectErrorAsync("realtime.filter_invalid");

            await asA.SubscribeAsync("pr", "presence.lobby");
            await asA.ExpectPresenceAsync("sync", "pr");
            await asA.SubscribeAsync("bc", "broadcast.lobby");
            await asA.SendAsync(new { type = "subscribe", id = "pr2", channel = "presence.lobby" });
            var exists = await asA.ExpectErrorAsync("realtime.subscription_exists");
            Assert.Contains("pr", exists.GetProperty("hint").GetString(), StringComparison.Ordinal);
            await asA.SendAsync(new { type = "subscribe", id = "PR", channel = "presence.Lobby" });
            await asA.ExpectAsync("subscribed");
            await asA.ExpectPresenceAsync("sync", "PR");

            await asA.SendAsync(new { type = "presence", id = "nope", state = new { } });
            await asA.ExpectErrorAsync("realtime.subscription_not_found");
            await asA.SendAsync(new { type = "presence", id = "bc", state = new { } });
            Assert.Equal("id", (await asA.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());
            await asA.SendAsync(new { type = "broadcast", id = "pr", @event = "x" });
            Assert.Equal("id", (await asA.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());
            await asA.SendAsync(new { type = "presence", id = "pr", state = One });
            Assert.Equal("state", (await asA.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "bad event" });
            Assert.Equal("event", (await asA.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());
            await asA.SendAsync(new { type = "broadcast", id = "bc" });
            Assert.Equal("event", (await asA.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());

            // Sizes: counted on the received text; the error never repeats the payload.
            var bigState = new { s = new string('x', 1024) };
            await asA.SendAsync(new { type = "presence", id = "pr", state = bigState });
            var tooLarge = await asA.ExpectErrorAsync("realtime.payload_too_large");
            Assert.Equal("pr", tooLarge.GetProperty("id").GetString());
            Assert.DoesNotContain("xxxx", tooLarge.GetRawText(), StringComparison.Ordinal);
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "big", payload = new string('y', 8200) });
            Assert.Equal("payload", (await asA.ExpectErrorAsync("realtime.payload_too_large")).GetProperty("field").GetString());

            // The state at exactly 1 KiB is fine.
            var exact = "{\"s\":\"" + new string('x', 1024 - 8) + "\"}";
            Assert.Equal(1024, exact.Length);
            await asA.SendTextAsync("{\"type\":\"presence\",\"id\":\"pr\",\"state\":" + exact + "}");
            await asA.ExpectPresenceAsync("join", "pr");

            // 49 more sends fit the window of 50 (the join above was one); the 51st is dropped, the socket stays open.
            for (var i = 0; i < 49; i++)
            {
                await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "tick", payload = i });
            }

            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "tick", payload = 50 });
            Assert.Equal("bc", (await asA.ExpectErrorAsync("realtime.room_rate_limited")).GetProperty("id").GetString());
            await asA.SendAsync(new { type = "presence", id = "pr", state = new { again = true } });
            await asA.ExpectErrorAsync("realtime.room_rate_limited");

            // An untrack is never rate limited.
            await asA.SendAsync(new { type = "presence", id = "pr", state = (object?)null });
            await asA.ExpectPresenceAsync("leave", "pr");
            await asA.ExpectNothingAsync();
        }
    }

    // covers: AC-2, AC-11
    [Fact]
    public async Task The_default_rule_lets_signed_in_users_and_bypass_callers_in_and_keeps_guests_out()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var (_, writer) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.RealtimeWrite], "Writer");
        var (_, reader) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead], "Reader");
        var (_, plainAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write"]);
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write", "admin"]);
        await host.StartRealtimeAsync();

        var (guest, _) = await host.SignedInAsync(project, null);
        var (agent, _) = await host.SignedInAsync(project, plainAgent);
        await using (guest)
        await using (agent)
        {
            foreach (var socket in new[] { guest, agent })
            {
                foreach (var channel in new[] { "presence.lobby", "broadcast.lobby" })
                {
                    await socket.SendAsync(new { type = "subscribe", id = "s", channel });
                    var refused = await socket.ExpectErrorAsync("realtime.channel_forbidden");
                    Assert.Equal("s", refused.GetProperty("id").GetString());
                }
            }
        }

        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        var (asReader, _) = await host.SignedInAsync(project, reader);
        var (asWriter, _) = await host.SignedInAsync(project, writer);
        var (asAgent, _) = await host.SignedInAsync(project, adminAgent);
        await using (asB)
        await using (asReader)
        await using (asWriter)
        await using (asAgent)
        {
            await asB.SubscribeAsync("bc", "broadcast.lobby");
            await asReader.SubscribeAsync("bc", "broadcast.lobby");
            await asReader.SubscribeAsync("pr", "presence.lobby");
            await asReader.ExpectPresenceAsync("sync", "pr");
            await asReader.SendAsync(new { type = "broadcast", id = "bc", @event = "hi" });
            await asReader.ExpectErrorAsync("realtime.send_forbidden");
            await asReader.SendAsync(new { type = "presence", id = "pr", state = new { } });
            await asReader.ExpectErrorAsync("realtime.send_forbidden");
            await asB.ExpectNothingAsync();

            await asWriter.SubscribeAsync("bc", "broadcast.lobby");
            await asWriter.SendAsync(new { type = "broadcast", id = "bc", @event = "from_key", payload = 1 });
            var fromKey = await asB.ExpectAsync("broadcast");
            Assert.Equal("api_key", fromKey.GetProperty("from").GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Null, fromKey.GetProperty("from").GetProperty("user_id").ValueKind);
            await asReader.ExpectAsync("broadcast");

            await asAgent.SubscribeAsync("bc", "broadcast.lobby");
            await asAgent.SendAsync(new { type = "broadcast", id = "bc", @event = "from_agent" });
            Assert.Equal("agent", (await asB.ExpectAsync("broadcast")).GetProperty("from").GetProperty("type").GetString());
        }

        // A rule naming owner lets A into A's inbox and refuses B.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
            new { prefix = "inbox", join = Owner, send = Owner }), Cancel), HttpStatusCode.Created, Cancel);
        var (inboxA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (inboxB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (inboxA)
        await using (inboxB)
        {
            await inboxA.SubscribeAsync("in", $"broadcast.inbox.{a.UserId}");
            await inboxB.SendAsync(new { type = "subscribe", id = "in", channel = $"broadcast.inbox.{a.UserId}" });
            await inboxB.ExpectErrorAsync("realtime.channel_forbidden");
        }

        // join any: a guest now joins the lobby, but send is still users.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
            new { prefix = "lobby", join = AnyOne }), Cancel), HttpStatusCode.Created, Cancel);
        var (later, _) = await host.SignedInAsync(project, null);
        await using (later)
        {
            await later.SubscribeAsync("pr", "presence.lobby");
            await later.ExpectPresenceAsync("sync", "pr");
            await later.SendAsync(new { type = "presence", id = "pr", state = new { } });
            await later.ExpectErrorAsync("realtime.send_forbidden");
        }
    }

    // covers: AC-2, AC-11
    [Fact]
    public async Task The_longest_prefix_wins_then_star_then_the_default()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        await host.StartRealtimeAsync();
        foreach (var (prefix, join) in new[] { ("*", "guests"), ("game", "users"), ("game.open", "any") })
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
                new { prefix, join = new[] { join } }), Cancel), HttpStatusCode.Created, Cancel);
        }

        var (guest, _) = await host.SignedInAsync(project, null);
        await using (guest)
        {
            await guest.SubscribeAsync("a", "broadcast.anything");              // * : guests
            await guest.SubscribeAsync("b", "broadcast.game.open.table1");      // game.open : any
            await guest.SendAsync(new { type = "subscribe", id = "c", channel = "broadcast.game.closed" }); // game : users
            await guest.ExpectErrorAsync("realtime.channel_forbidden");
            await guest.SendAsync(new { type = "subscribe", id = "d", channel = "broadcast.gameX" });     // not a segment match: *
            await guest.ExpectAsync("subscribed");
        }

        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        await using (asUser)
        {
            await asUser.SendAsync(new { type = "subscribe", id = "a", channel = "broadcast.anything" });
            await asUser.ExpectErrorAsync("realtime.channel_forbidden");
        }
    }

    // covers: AC-4
    [Fact]
    public async Task Every_ending_removes_the_member_and_the_room_hears_leave()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var watcher = await client.SignedInUserAsync(key, project, Cancel);
        var signedOut = await client.SignedInUserAsync(key, project, Cancel);
        var blocked = await client.SignedInUserAsync(key, project, Cancel);
        var deleted = await client.SignedInUserAsync(key, project, Cancel);
        var (keyBody, revokedKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.RealtimeWrite], "Tracked");
        var (agentBody, agentToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write", "admin"]);
        await host.StartRealtimeAsync();

        var (asWatcher, _) = await host.SignedInAsync(project, watcher.AccessToken);
        await using (asWatcher)
        {
            await asWatcher.SubscribeAsync("pr", "presence.room");
            await asWatcher.ExpectPresenceAsync("sync", "pr");
            var sockets = new List<RealtimeClient>();
            try
            {
                foreach (var token in new[] { signedOut.AccessToken, blocked.AccessToken, deleted.AccessToken, revokedKey, agentToken })
                {
                    var (socket, _) = await host.SignedInAsync(project, token);
                    sockets.Add(socket);
                    await socket.SubscribeAsync("pr", "presence.room");
                    await socket.ExpectPresenceAsync("sync", "pr");
                    await socket.SendAsync(new { type = "presence", id = "pr", state = new { n = sockets.Count } });
                    await socket.ExpectPresenceAsync("join", "pr");
                    await asWatcher.ExpectPresenceAsync("join", "pr");
                }

                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", signedOut.AccessToken, project), Cancel)).StatusCode);
                await JsonAsync(await client.UpdateUserAsync(key, project, blocked.UserId, new { blocked = true }, Cancel), HttpStatusCode.OK, Cancel);
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{deleted.UserId}", key, project), Cancel)).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{keyBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{agentBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
                await host.DeliverAsync();

                var left = new List<int>();
                for (var i = 0; i < 5; i++)
                {
                    var member = Assert.Single(Members(await asWatcher.ExpectPresenceAsync("leave", "pr")));
                    left.Add(member.GetProperty("state").GetProperty("n").GetInt32());
                }

                Assert.Equal([1, 2, 3, 4, 5], left.Order());
                // Each closed socket may first hear the others' joins and leaves; then its ending, then the close.
                foreach (var socket in sockets)
                {
                    var frames = new List<JsonElement>();
                    while (await socket.ReceiveAsync() is { } frame)
                    {
                        frames.Add(frame);
                    }

                    Assert.Single(frames, f => f.GetProperty("type").GetString() == "error");
                    Assert.Equal("error", frames[^1].GetProperty("type").GetString());
                    Assert.True((int)socket.Socket.CloseStatus!.Value >= 4000);
                }

                await host.WaitForConnectionsAsync(1);
                await asWatcher.ExpectNothingAsync();

                // A newcomer's sync lists nobody from the closed sockets.
                var (fresh, _) = await host.SignedInAsync(project, watcher.AccessToken);
                await using (fresh)
                {
                    await fresh.SubscribeAsync("pr", "presence.room");
                    Assert.Empty(Members(await fresh.ExpectPresenceAsync("sync", "pr")));
                }
            }
            finally
            {
                foreach (var socket in sockets)
                {
                    await socket.DisposeAsync();
                }
            }
        }
    }

    // covers: AC-4
    [Fact]
    public async Task A_revoked_signing_key_an_expired_token_and_a_deleted_project_remove_their_members()
    {
        var clock = new TimerClock();
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.RealtimeWrite], "Watcher");
        var oldKid = await client.SignedInUserAsync(key, project, Cancel);
        var alsoOldKid = await client.SignedInUserAsync(key, project, Cancel);
        var keys = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var firstKey = keys.GetProperty("data")[0].GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel);
        var expiring = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (watcher, _) = await host.SignedInAsync(project, watcherKey);
        var sockets = new List<RealtimeClient>();
        await using (watcher)
        {
            try
            {
                await watcher.SubscribeAsync("pr", "presence.room");
                await watcher.ExpectPresenceAsync("sync", "pr");
                await watcher.SendAsync(new { type = "presence", id = "pr", state = new { n = 0 } });
                await watcher.ExpectPresenceAsync("join", "pr");
                foreach (var user in new[] { oldKid, alsoOldKid, expiring })
                {
                    var (socket, _) = await host.SignedInAsync(project, user.AccessToken);
                    sockets.Add(socket);
                    await socket.SubscribeAsync("pr", "presence.room");
                    await socket.ExpectPresenceAsync("sync", "pr");
                    await socket.SendAsync(new { type = "presence", id = "pr", state = new { n = sockets.Count } });
                    await watcher.ExpectPresenceAsync("join", "pr");
                }

                // Revoking the key that signed two of the tokens takes both out of the room at its place in the log.
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{firstKey}", admin, project), Cancel)).StatusCode);
                await host.DeliverAsync();
                var left = new List<int>();
                for (var i = 0; i < 2; i++)
                {
                    left.Add(Assert.Single(Members(await watcher.ExpectPresenceAsync("leave", "pr"))).GetProperty("state").GetProperty("n").GetInt32());
                }

                Assert.Equal([1, 2], left.Order());

                // The third token runs out without a renew: its member leaves when the socket closes.
                clock.Advance(TimeSpan.FromMinutes(16));
                Assert.Equal(3, Assert.Single(Members(await watcher.ExpectPresenceAsync("leave", "pr"))).GetProperty("state").GetProperty("n").GetInt32());
                await host.WaitForConnectionsAsync(1);

                // Deleting the project closes the watcher too, and no member of any room is left behind.
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
                await host.DeliverAsync();
                await watcher.ExpectErrorAsync("realtime.project_gone");
                Assert.Equal(4004, await watcher.ExpectCloseAsync());
                await host.WaitForConnectionsAsync(0);
                Assert.Equal(0, host.Connections().Projects.Sum(e => e.Rooms.MemberCount));
            }
            finally
            {
                foreach (var socket in sockets)
                {
                    await socket.DisposeAsync();
                }
            }
        }
    }

    // covers: AC-4
    [Fact]
    public async Task Unsubscribing_from_presence_leaves_the_room()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asA)
        await using (asB)
        {
            await asA.SubscribeAsync("pr", "presence.room");
            await asA.ExpectPresenceAsync("sync", "pr");
            await asB.SubscribeAsync("pr", "presence.room");
            await asB.ExpectPresenceAsync("sync", "pr");
            await asB.SendAsync(new { type = "presence", id = "pr", state = new { } });
            await asB.ExpectPresenceAsync("join", "pr");
            await asA.ExpectPresenceAsync("join", "pr");

            await asB.SendAsync(new { type = "unsubscribe", id = "pr" });
            await asB.ExpectAsync("unsubscribed");
            await asA.ExpectPresenceAsync("leave", "pr");
            await asB.ExpectNothingAsync();
        }
    }

    // covers: AC-10
    [Fact]
    public async Task Rule_and_label_changes_end_subscriptions_and_take_send_away_in_log_order()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await JsonAsync(await client.UpdateUserAsync(key, project, a.UserId, new { labels = Staff }, Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.UpdateUserAsync(key, project, b.UserId, new { labels = Staff }, Cancel), HttpStatusCode.OK, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asA)
        await using (asB)
        {
            foreach (var socket in new[] { asA, asB })
            {
                await socket.SubscribeAsync("pr", "presence.staff.room");
                await socket.ExpectPresenceAsync("sync", "pr");
                await socket.SubscribeAsync("bc", "broadcast.staff.room");
            }

            await asA.SendAsync(new { type = "presence", id = "pr", state = new { who = "A" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");
            await asB.SendAsync(new { type = "presence", id = "pr", state = new { who = "B" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");

            // Send narrowed to label:lead (nobody): both leave; their subscriptions stay.
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
                new { prefix = "staff", join = StaffLabel, send = LeadLabel }), Cancel), HttpStatusCode.Created, Cancel);
            await host.DeliverAsync();
            var framesA = new List<JsonElement> { await asA.ReceiveFrameAsync(), await asA.ReceiveFrameAsync(), await asA.ReceiveFrameAsync() };
            Assert.Equal(2, framesA.Count(f => f.GetProperty("type").GetString() == "presence" && f.GetProperty("event").GetString() == "leave"));
            Assert.Equal("realtime.send_forbidden", Assert.Single(framesA, f => f.GetProperty("type").GetString() == "error").GetProperty("code").GetString());
            await asB.ReceiveFrameAsync();
            await asB.ReceiveFrameAsync();
            await asB.ReceiveFrameAsync();
            await asB.SendAsync(new { type = "broadcast", id = "bc", @event = "x" });
            await asB.ExpectErrorAsync("realtime.send_forbidden");

            // Send back to the label: A tracks again. Then B loses the label: B's subscriptions end.
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/realtime/room_rules/staff", admin, project,
                new { send = StaffLabel }), Cancel), HttpStatusCode.OK, Cancel);
            await host.DeliverAsync();
            await asA.SendAsync(new { type = "presence", id = "pr", state = new { who = "A" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");
            await asB.SendAsync(new { type = "presence", id = "pr", state = new { who = "B" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");

            await JsonAsync(await client.UpdateUserAsync(key, project, b.UserId, new { labels = Array.Empty<string>() }, Cancel), HttpStatusCode.OK, Cancel);
            await host.DeliverAsync();
            var leftB = Assert.Single(Members(await asA.ExpectPresenceAsync("leave", "pr")));
            Assert.Equal(b.UserId, leftB.GetProperty("caller").GetProperty("user_id").GetString());
            var ended = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                var frame = await asB.ReceiveFrameAsync();
                if (frame.GetProperty("type").GetString() == "unsubscribed")
                {
                    Assert.Equal("realtime.channel_forbidden", frame.GetProperty("reason").GetString());
                    ended.Add(frame.GetProperty("id").GetString()!);
                }
            }

            // B may also see its own leave and the user.updated it does not subscribe to is not sent; drain to the pong.
            while (ended.Count < 2)
            {
                var frame = await asB.ReceiveFrameAsync();
                if (frame.GetProperty("type").GetString() == "unsubscribed")
                {
                    ended.Add(frame.GetProperty("id").GetString()!);
                }
            }

            Assert.Equal(["bc", "pr"], ended.Order(StringComparer.Ordinal));
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "after" });
            await asB.ExpectNothingAsync();
        }
    }

    // covers: AC-7
    [Fact]
    public async Task Two_projects_with_the_same_room_share_nothing()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (x, xKey) = await client.RoomProjectAsync(admin, "X");
        var (y, yKey) = await client.RoomProjectAsync(admin, "Y");
        var inX = await client.SignedInUserAsync(xKey, x, Cancel);
        var inX2 = await client.SignedInUserAsync(xKey, x, Cancel);
        var inY = await client.SignedInUserAsync(yKey, y, Cancel);
        await host.StartRealtimeAsync();

        var (asX, _) = await host.SignedInAsync(x, inX.AccessToken);
        var (asX2, _) = await host.SignedInAsync(x, inX2.AccessToken);
        var (asY, _) = await host.SignedInAsync(y, inY.AccessToken);
        await using (asX)
        await using (asX2)
        await using (asY)
        {
            foreach (var socket in new[] { asX, asX2, asY })
            {
                await socket.SubscribeAsync("pr", "presence.chat");
                await socket.ExpectPresenceAsync("sync", "pr");
                await socket.SubscribeAsync("bc", "broadcast.chat");
            }

            await asY.SendAsync(new { type = "presence", id = "pr", state = new { project = "Y" } });
            await asY.ExpectPresenceAsync("join", "pr");
            await asX.SendAsync(new { type = "presence", id = "pr", state = new { project = "X" } });
            await asX.ExpectPresenceAsync("join", "pr");
            await asX2.ExpectPresenceAsync("join", "pr");
            await asX.SendAsync(new { type = "broadcast", id = "bc", @event = "hello" });
            await asX2.ExpectAsync("broadcast");
            await asY.ExpectNothingAsync();

            var (late, _) = await host.SignedInAsync(x, inX2.AccessToken);
            await using (late)
            {
                await late.SubscribeAsync("pr", "presence.chat");
                var member = Assert.Single(Members(await late.ExpectPresenceAsync("sync", "pr")));
                Assert.Equal("X", member.GetProperty("state").GetProperty("project").GetString());
            }
        }
    }

    // covers: AC-13
    [Fact]
    public async Task Presence_and_broadcast_write_nothing()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();
        var superuser = postgres.SuperuserFor(owner);
        const string Counts = """
            SELECT (SELECT count(*) FROM core.outbox_events) || '/' || (SELECT count(*) FROM core.events) || '/' ||
                   (SELECT count(*) FROM core.audit_events) || '/' || (SELECT count(*) FROM core.jobs)
            """;
        var before = await ScalarAsync<string>(superuser, Counts, Cancel);

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asA)
        await using (asB)
        {
            await asA.SubscribeAsync("pr", "presence.quiet-room");
            await asA.ExpectPresenceAsync("sync", "pr");
            await asA.SubscribeAsync("bc", "broadcast.quiet-room");
            await asB.SubscribeAsync("bc", "broadcast.quiet-room");
            await asA.SendAsync(new { type = "presence", id = "pr", state = new { secret = "quiet-state" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "quiet-event", payload = "quiet-payload" });
            await asB.ExpectAsync("broadcast");
        }

        await host.WaitForConnectionsAsync(0);
        Assert.Equal(before, await ScalarAsync<string>(superuser, Counts, Cancel));
        var logs = string.Join('\n', host.Logs.Entries.Select(e => e.Message + " " + e.Exception));
        foreach (var secret in new[] { "quiet-room", "quiet-state", "quiet-event", "quiet-payload" })
        {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
        }
    }

    private static JsonElement[] Members(JsonElement presence) => [.. presence.GetProperty("members").EnumerateArray()];
}

/// <summary>Spec 0044 helpers: a project for rooms and the presence frame reader.</summary>
internal static class RoomTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A project with a server key holding the auth scopes, to make users.</summary>
    public static async Task<(string Project, string Key)> RoomProjectAsync(this HttpClient client, TestSession admin, string name = "Rooms")
    {
        var project = await client.CreateProjectIdAsync(admin, name, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        return (project, key);
    }

    /// <summary>The next message, which must be a <c>presence</c> frame with this event for this subscription.</summary>
    public static async Task<JsonElement> ExpectPresenceAsync(this RealtimeClient client, string presenceEvent, string id)
    {
        var frame = await client.ExpectAsync("presence");
        Assert.True(frame.GetProperty("event").GetString() == presenceEvent && frame.GetProperty("id").GetString() == id,
            $"Expected presence {presenceEvent} on {id}, got {frame.GetRawText()}");
        return frame;
    }

    /// <summary>The next message, whatever it is; fails on a close.</summary>
    public static async Task<JsonElement> ReceiveFrameAsync(this RealtimeClient client) =>
        await client.ReceiveAsync() ?? throw new InvalidOperationException("The socket closed.");
}
