using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0044 limits over real sockets: room capacity, the project frame budget, the order of checks and one process.</summary>
public sealed class RealtimeRoomLimitsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] AnyOne = ["any"];

    // covers: AC-2, AC-3, AC-6
    [Fact]
    public async Task Full_rooms_refuse_and_the_project_frame_budget_refuses_a_send_whole()
    {
        // Timestamps stand still, so the frame bucket never refills and the window never passes until the test says so.
        var ticks = new FrozenTicks();
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:MaxRoomSubscribers"] = "3",
            ["Realtime:MaxPresenceMembers"] = "2",
            ["Realtime:MaxRoomFramesPerSecond"] = "100",
        }, ticks);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var users = new List<TestUser>();
        for (var i = 0; i < 4; i++)
        {
            users.Add(await client.SignedInUserAsync(key, project, Cancel));
        }

        await host.StartRealtimeAsync();
        var sockets = new List<RealtimeClient>();
        foreach (var user in users)
        {
            sockets.Add((await host.SignedInAsync(project, user.AccessToken)).Client);
        }

        try
        {
            var (a, b, c, d) = (sockets[0], sockets[1], sockets[2], sockets[3]);
            foreach (var socket in new[] { a, b, c })
            {
                await socket.SubscribeAsync("pr", "presence.cap");
                await socket.ExpectPresenceAsync("sync", "pr");
                await socket.SubscribeAsync("bc", "broadcast.cap");
            }

            // The fourth subscription to each room channel is refused; each channel counts on its own.
            await d.SendAsync(new { type = "subscribe", id = "pr", channel = "presence.cap" });
            await d.ExpectErrorAsync("realtime.room_full");
            await d.SendAsync(new { type = "subscribe", id = "bc", channel = "broadcast.cap" });
            await d.ExpectErrorAsync("realtime.room_full");
            await d.SubscribeAsync("other", "presence.cap2");
            await d.ExpectPresenceAsync("sync", "other");

            // Two members fit; a third join is refused, while a member's update and a rejoin after a leave still work.
            await a.SendAsync(new { type = "presence", id = "pr", state = new { n = "a" } });
            await b.SendAsync(new { type = "presence", id = "pr", state = new { n = "b" } });
            foreach (var socket in new[] { a, b, c })
            {
                await socket.ExpectPresenceAsync("join", "pr");
                await socket.ExpectPresenceAsync("join", "pr");
            }

            await c.SendAsync(new { type = "presence", id = "pr", state = new { n = "c" } });
            Assert.Equal("pr", (await c.ExpectErrorAsync("realtime.room_full")).GetProperty("id").GetString());
            await a.SendAsync(new { type = "presence", id = "pr", state = new { n = "a2" } });
            foreach (var socket in new[] { a, b, c })
            {
                await socket.ExpectPresenceAsync("update", "pr");
            }

            await a.SendAsync(new { type = "presence", id = "pr", state = (object?)null });
            foreach (var socket in new[] { a, b, c })
            {
                await socket.ExpectPresenceAsync("leave", "pr");
            }

            await c.SendAsync(new { type = "presence", id = "pr", state = new { n = "c" } });
            foreach (var socket in new[] { a, b, c })
            {
                await socket.ExpectPresenceAsync("join", "pr");
            }

            // Joins and updates are charged per recipient (a leave is not): 4 times 3 is 12 of the project's 100. Each
            // broadcast costs 2 (the two others): a sends 30 (60 frames) and b 14 (28), so the bucket is empty and b's next
            // send is refused whole, reaching nobody.
            for (var i = 0; i < 30; i++)
            {
                await a.SendAsync(new { type = "broadcast", id = "bc", @event = "tick", payload = i });
            }

            for (var i = 0; i < 14; i++)
            {
                await b.SendAsync(new { type = "broadcast", id = "bc", @event = "tock", payload = i });
            }

            await DrainAsync(a, 14);
            await DrainAsync(b, 30);
            await DrainAsync(c, 44);
            await b.SendAsync(new { type = "broadcast", id = "bc", @event = "tock", payload = "over" });
            var refused = await b.ExpectErrorAsync("realtime.room_rate_limited");
            Assert.Equal("bc", refused.GetProperty("id").GetString());
            Assert.Contains("too many frames", refused.GetProperty("message").GetString(), StringComparison.Ordinal);
            await a.ExpectNothingAsync();
            await c.ExpectNothingAsync();

            // A second later the bucket is full again.
            ticks.Advance(TimeSpan.FromSeconds(1));
            await b.SendAsync(new { type = "broadcast", id = "bc", @event = "tock", payload = "again" });
            Assert.Equal("again", (await a.ExpectAsync("broadcast")).GetProperty("payload").GetString());
            Assert.Equal("again", (await c.ExpectAsync("broadcast")).GetProperty("payload").GetString());
        }
        finally
        {
            foreach (var socket in sockets)
            {
                await socket.DisposeAsync();
            }
        }
    }

    // covers: AC-6, AC-11
    [Fact]
    public async Task Size_is_checked_before_the_right_to_send_and_a_refused_send_reaches_nobody()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
            new { prefix = "lobby", join = AnyOne }), Cancel), HttpStatusCode.Created, Cancel);
        await host.StartRealtimeAsync();

        var (guest, _) = await host.SignedInAsync(project, null);
        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        await using (guest)
        await using (asA)
        {
            await asA.SubscribeAsync("pr", "presence.lobby");
            await asA.ExpectPresenceAsync("sync", "pr");
            await asA.SubscribeAsync("bc", "broadcast.lobby");
            await guest.SubscribeAsync("pr", "presence.lobby");
            await guest.ExpectPresenceAsync("sync", "pr");
            await guest.SubscribeAsync("bc", "broadcast.lobby");

            // A guest may join the lobby but not send: a too large message is refused for its size first.
            await guest.SendAsync(new { type = "broadcast", id = "bc", @event = "big", payload = new string('y', 8200) });
            await guest.ExpectErrorAsync("realtime.payload_too_large");
            await guest.SendAsync(new { type = "presence", id = "pr", state = new { s = new string('x', 1100) } });
            await guest.ExpectErrorAsync("realtime.payload_too_large");
            await guest.SendAsync(new { type = "broadcast", id = "bc", @event = "small", payload = "guest-payload" });
            Assert.DoesNotContain("guest-payload", (await guest.ExpectErrorAsync("realtime.send_forbidden")).GetRawText(), StringComparison.Ordinal);
            await guest.SendAsync(new { type = "presence", id = "pr", state = new { n = "guest" } });
            await guest.ExpectErrorAsync("realtime.send_forbidden");
            await asA.ExpectNothingAsync();

            // The guest still sees the signed in member and hears the room.
            await asA.SendAsync(new { type = "presence", id = "pr", state = new { n = "a" } });
            await asA.ExpectPresenceAsync("join", "pr");
            var join = await guest.ExpectPresenceAsync("join", "pr");
            Assert.Equal(a.UserId, join.GetProperty("members")[0].GetProperty("caller").GetProperty("user_id").GetString());
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "hello" });
            Assert.Equal("hello", (await guest.ExpectAsync("broadcast")).GetProperty("event").GetString());
        }
    }

    // covers: AC-12
    [Fact]
    public async Task Rooms_live_in_one_process_and_a_second_host_on_the_same_database_shares_none()
    {
        var keys = new Dictionary<string, string> { ["Secrets:MasterKey"] = OrvanoAppFactory.NewMasterKey() };
        var (first, owner, admin) = await StartWithRowsAsync(postgres, Cancel, keys);
        await using var _first = first;
        await using var second = await PipelineTestHost.Create(owner, settings: Settings(keys), consumers: false).StartAsync(Cancel);
        using var client = first.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var c = await client.SignedInUserAsync(key, project, Cancel);
        await first.StartRealtimeAsync();
        await second.StartRealtimeAsync();

        var (onFirst, _) = await first.SignedInAsync(project, a.AccessToken);
        var (onSecond, _) = await second.SignedInAsync(project, b.AccessToken);
        var (alsoSecond, _) = await second.SignedInAsync(project, c.AccessToken);
        await using (onFirst)
        await using (onSecond)
        await using (alsoSecond)
        {
            await onFirst.SubscribeAsync("pr", "presence.doc");
            await onFirst.ExpectPresenceAsync("sync", "pr");
            await onFirst.SubscribeAsync("bc", "broadcast.doc");
            await onFirst.SendAsync(new { type = "presence", id = "pr", state = new { n = "a" } });
            await onFirst.ExpectPresenceAsync("join", "pr");

            // The second process has its own, empty room of the same name.
            await onSecond.SubscribeAsync("pr", "presence.doc");
            Assert.Equal(0, (await onSecond.ExpectPresenceAsync("sync", "pr")).GetProperty("members").GetArrayLength());
            await onSecond.SubscribeAsync("bc", "broadcast.doc");
            await alsoSecond.SubscribeAsync("bc", "broadcast.doc");

            await onFirst.SendAsync(new { type = "broadcast", id = "bc", @event = "from_first" });
            await onSecond.ExpectNothingAsync();
            await alsoSecond.SendAsync(new { type = "broadcast", id = "bc", @event = "from_second" });
            Assert.Equal("from_second", (await onSecond.ExpectAsync("broadcast")).GetProperty("event").GetString());
            await onFirst.ExpectNothingAsync();
        }
    }

    // covers: AC-4, AC-6
    [Fact]
    public async Task A_recipient_that_stops_reading_is_closed_and_the_room_keeps_receiving()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:SendQueueMessages"] = "10" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var sender = await client.SignedInUserAsync(key, project, Cancel);
        var reader = await client.SignedInUserAsync(key, project, Cancel);
        var stalled = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asSender, _) = await host.SignedInAsync(project, sender.AccessToken);
        var (asReader, _) = await host.SignedInAsync(project, reader.AccessToken);
        await using (asSender)
        await using (asReader)
        {
            await asSender.SubscribeAsync("pr", "presence.doc");
            await asSender.ExpectPresenceAsync("sync", "pr");
            await asSender.SubscribeAsync("bc", "broadcast.doc");
            await asReader.SubscribeAsync("bc", "broadcast.doc");
            var stuck = new ScriptedWebSocket();
            var run = await RunScriptedAsync(host, project, stuck);
            stuck.Send(new { type = "auth", token = stalled.AccessToken });
            Assert.Equal("ready", (await stuck.NextAsync()).GetProperty("type").GetString());
            stuck.Send(new { type = "subscribe", id = "pr", channel = "presence.doc" });
            Assert.Equal("subscribed", (await stuck.NextAsync()).GetProperty("type").GetString());
            Assert.Equal("sync", (await stuck.NextAsync()).GetProperty("event").GetString());
            stuck.Send(new { type = "presence", id = "pr", state = new { n = "stuck" } });
            Assert.Equal("join", (await stuck.NextAsync()).GetProperty("event").GetString());
            await asSender.ExpectPresenceAsync("join", "pr");
            stuck.Send(new { type = "subscribe", id = "bc", channel = "broadcast.doc" });
            Assert.Equal("subscribed", (await stuck.NextAsync()).GetProperty("type").GetString());
            stuck.Stall();

            // 30 broadcasts: the reader gets every one in order while the stalled queue passes its 10 and closes.
            for (var i = 0; i < 30; i++)
            {
                await asSender.SendAsync(new { type = "broadcast", id = "bc", @event = "tick", payload = i });
                Assert.Equal(i, (await asReader.ExpectAsync("broadcast")).GetProperty("payload").GetInt32());
                await stuck.SendStuck.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            }

            await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            Assert.True(stuck.Aborted);

            // Its member left the room; the sender heard the leave and nothing else.
            var leave = await asSender.ExpectPresenceAsync("leave", "pr");
            Assert.Equal("stuck", leave.GetProperty("members")[0].GetProperty("state").GetProperty("n").GetString());
            await asSender.ExpectNothingAsync();
            await host.WaitForConnectionsAsync(2);
        }
    }

    // covers: AC-4
    [Fact]
    public async Task Sockets_closed_while_their_track_is_in_flight_leave_no_member_behind()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        for (var round = 0; round < 20; round++)
        {
            var (socket, _) = await host.SignedInAsync(project, user.AccessToken);
            await socket.SubscribeAsync("pr", "presence.race");
            await socket.ExpectPresenceAsync("sync", "pr");
            await socket.SendAsync(new { type = "presence", id = "pr", state = new { round } });
            if (round % 2 == 0)
            {
                socket.Socket.Abort();
            }

            await socket.DisposeAsync();
        }

        await host.WaitForConnectionsAsync(0);
        Assert.Equal(0, host.Connections().Projects.Sum(e => e.Rooms.MemberCount));
        var (fresh, _) = await host.SignedInAsync(project, user.AccessToken);
        await using (fresh)
        {
            await fresh.SubscribeAsync("pr", "presence.race");
            Assert.Equal(0, (await fresh.ExpectPresenceAsync("sync", "pr")).GetProperty("members").GetArrayLength());
        }
    }

    // covers: AC-13
    [Fact]
    public async Task Room_metrics_count_by_kind_and_result_and_never_hold_a_room_or_payload()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.realtime.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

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
            foreach (var socket in new[] { asA, asB })
            {
                await socket.SubscribeAsync("pr", "presence.metric-room");
                await socket.ExpectPresenceAsync("sync", "pr");
                await socket.SubscribeAsync("bc", "broadcast.metric-room");
            }

            await asA.SendAsync(new { type = "presence", id = "pr", state = new { secret = "metric-state-value" } });
            await asA.ExpectPresenceAsync("join", "pr");
            await asB.ExpectPresenceAsync("join", "pr");
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "metric-event-name", payload = "metric-payload-value" });
            await asB.ExpectAsync("broadcast");
            await asA.SendAsync(new { type = "broadcast", id = "bc", @event = "x", payload = new string('x', 9000) });
            await asA.ExpectErrorAsync("realtime.payload_too_large");
            listener.RecordObservableInstruments();
            Assert.Contains(measured, m => m.StartsWith("orvano.realtime.presence.members", StringComparison.Ordinal));
            Assert.Contains(measured, m => m.StartsWith("orvano.realtime.rooms", StringComparison.Ordinal));
        }

        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.room_messages", StringComparison.Ordinal) && m.Contains("kind=presence", StringComparison.Ordinal) && m.Contains("result=sent", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.room_messages", StringComparison.Ordinal) && m.Contains("kind=broadcast", StringComparison.Ordinal) && m.Contains("result=sent", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.room_messages", StringComparison.Ordinal) && m.Contains("result=too_large", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.room_frames", StringComparison.Ordinal) && m.Contains("kind=broadcast", StringComparison.Ordinal));
        var everything = string.Join('\n', measured) + '\n' + string.Join('\n', host.Logs.Entries.Select(e => e.Message + " " + e.Exception));
        foreach (var secret in new[] { "metric-room", "metric-state-value", "metric-event-name", "metric-payload-value", a.AccessToken })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }
    }

    // Runs a connection over a scripted socket the way the endpoint does, after the upgrade.
    private static async Task<Task> RunScriptedAsync(OrvanoAppFactory host, string project, ScriptedWebSocket socket)
    {
        var summary = await host.Services.GetRequiredService<IProjectDirectory>().FindAsync(ProjectId.Parse(project, null), Cancel);
        var connection = new RealtimeConnection(summary!, null, host.Services.GetRequiredService<ConnectionServices>());
        Assert.Equal(SlotRefusal.None, host.Connections().TryOpen(connection));
        connection.Attach(socket);
        return Task.Run(() => connection.RunAsync(CancellationToken.None), CancellationToken.None);
    }

    private static async Task DrainAsync(RealtimeClient socket, int broadcasts)
    {
        for (var i = 0; i < broadcasts; i++)
        {
            await socket.ExpectAsync("broadcast");
        }
    }

    // Real wall clock time, but timestamps move only when the test advances them.
    private sealed class FrozenTicks : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
