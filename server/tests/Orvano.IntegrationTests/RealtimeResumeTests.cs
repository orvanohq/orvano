using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0046: a dropped client resumes from its cursor and gets exactly the events it missed, once, in order.</summary>
public sealed class RealtimeResumeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-1, AC-2, AC-3, AC-4, AC-10
    [Fact]
    public async Task A_dropped_user_resumes_with_a_refreshed_token_and_gets_the_missed_events_once_in_order()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (first, ready) = await host.SignedInAsync(project, a.AccessToken);
        ready.Cursor();
        await first.SubscribeAsync("notes", "db.default.notes");
        await first.SubscribeAsync("me", "account");
        await client.InsertAsync(a.AccessToken, project, "notes", new { title = "seen" });
        await host.DeliverAsync();
        var seen = await first.ExpectAsync("event");
        var cursor = seen.Cursor();

        // The TCP stream is cut: no close frame.
        await first.DisposeAsync();
        await host.WaitForConnectionsAsync(0);

        var created = await client.InsertAsync(a.AccessToken, project, "notes", new { title = "created while away" });
        var id = created.GetProperty("id").GetString();
        await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"notes/{id}", a.AccessToken, project, new { title = "updated while away" }));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"notes/{id}", a.AccessToken, project), Cancel)).StatusCode);
        await client.StartSessionAsync(key, project, a.UserId, Cancel);
        await host.DeliverAsync();

        // The same session, a refreshed access token.
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, a.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        var (second, _) = await host.SignedInAsync(project, refreshed.GetProperty("access_token").GetString());
        await using (second)
        {
            await second.ResumeAsync(cursor, ("notes", "db.default.notes"), ("me", "account"));
            var replayed = new List<(string[] Subscriptions, JsonElement Event, string Cursor)>();
            for (var i = 0; i < 4; i++)
            {
                var message = await second.ExpectAsync("event");
                replayed.Add(([.. message.GetProperty("subscriptions").EnumerateArray().Select(s => s.GetString()!)], message.GetProperty("event"), message.Cursor()));
            }

            Assert.Equal(["db.row.created", "db.row.updated", "db.row.deleted", "user_session.created"], replayed.Select(r => r.Event.GetProperty("type").GetString()));
            Assert.Equal(["notes"], replayed[0].Subscriptions);
            Assert.Equal(["me"], replayed[3].Subscriptions);
            Assert.False(replayed[3].Event.GetProperty("data").GetProperty("current").GetBoolean());
            Assert.Equal("updated while away", replayed[1].Event.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            Assert.DoesNotContain(replayed, r => r.Event.GetProperty("id").GetString() == seen.GetProperty("event").GetProperty("id").GetString());
            await second.ExpectResumedAsync(null, 4);

            // Then live events, and nothing twice.
            await host.DeliverAsync();
            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "live" });
            await host.DeliverAsync();
            Assert.Equal("live", await second.ExpectTitleAsync());
            await second.ExpectNothingAsync();
        }
    }

    // covers: AC-10
    [Fact]
    public async Task A_cursor_from_a_stopped_process_resumes_on_another_process_of_the_same_database()
    {
        var masterKey = OrvanoAppFactory.NewMasterKey();
        var shared = new Dictionary<string, string> { ["Secrets:MasterKey"] = masterKey };
        var (first, owner, admin) = await StartWithRowsAsync(postgres, Cancel, shared);
        string project, key, cursor;
        TestUser a;
        await using (first)
        {
            using var client = first.Client();
            (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
            a = await client.SignedInUserAsync(key, project, Cancel);
            await first.StartRealtimeAsync();
            var (socket, _) = await first.SignedInAsync(project, a.AccessToken);
            await socket.SubscribeAsync("notes", "db.default.notes");
            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "on the first process" });
            await first.DeliverAsync();
            cursor = (await socket.ExpectAsync("event")).Cursor();
            await socket.DisposeAsync();
        }

        // The first process is gone; a second one on the same database and master key serves the client.
        await using var second = await PipelineTestHost.Create(owner, settings: Settings(shared), consumers: false, configure: services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            RowProbes.Register(services);
        }).StartAsync(Cancel);
        using var secondClient = second.Client();
        await second.StartRealtimeAsync();
        await secondClient.InsertAsync(a.AccessToken, project, "notes", new { title = "while no process held the socket" });
        await second.DeliverAsync();

        var (resumed, _) = await second.SignedInAsync(project, a.AccessToken);
        await using (resumed)
        {
            await resumed.ResumeAsync(cursor, ("notes", "db.default.notes"));
            Assert.Equal("while no process held the socket", await resumed.ExpectTitleAsync());
            await resumed.ExpectResumedAsync(null, 1);
            await secondClient.InsertAsync(a.AccessToken, project, "notes", new { title = "live on the second process" });
            await second.DeliverAsync();
            Assert.Equal("live on the second process", await resumed.ExpectTitleAsync());
            await resumed.ExpectNothingAsync();
        }

    }

    // covers: AC-1
    [Fact]
    public async Task A_client_resumes_from_its_ready_cursor_or_its_pong_cursor()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();

        // Dropped before any event: the ready cursor is enough.
        var (quiet, ready) = await host.SignedInAsync(project, null);
        await quiet.DisposeAsync();
        await client.InsertAsync(key, project, "notes", new { title = "after ready" });
        await host.DeliverAsync();
        var (fromReady, _) = await host.SignedInAsync(project, null);
        await using (fromReady)
        {
            await fromReady.ResumeAsync(ready.Cursor(), ("notes", "db.default.notes"));
            Assert.Equal("after ready", await fromReady.ExpectTitleAsync());
            await fromReady.ExpectResumedAsync(null, 1);
        }

        // A quiet subscriber pings, drops, and resumes from the pong's cursor.
        var (pinger, _) = await host.SignedInAsync(project, null);
        await pinger.SubscribeAsync("notes", "db.default.notes");
        await client.InsertAsync(key, project, "notes", new { title = "before the ping" });
        await host.DeliverAsync();
        var eventCursor = (await pinger.ExpectAsync("event")).Cursor();
        await pinger.SendAsync(new { type = "ping" });
        var pongCursor = (await pinger.ExpectAsync("pong")).Cursor();
        Assert.NotEqual(eventCursor, pongCursor);
        await pinger.DisposeAsync();
        await client.InsertAsync(key, project, "notes", new { title = "after the pong" });
        await host.DeliverAsync();

        var (fromPong, _) = await host.SignedInAsync(project, null);
        await using (fromPong)
        {
            await fromPong.ResumeAsync(pongCursor, ("notes", "db.default.notes"));
            Assert.Equal("after the pong", await fromPong.ExpectTitleAsync());
            await fromPong.ExpectResumedAsync(null, 1);
            await fromPong.ExpectNothingAsync();
        }
    }

    // covers: AC-4, AC-9
    [Fact]
    public async Task Events_the_dispatcher_reaches_after_the_replay_are_not_sent_twice()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();

        var (socket, ready) = await host.SignedInAsync(project, null);
        await using (socket)
        {
            // In the log, not yet dispatched: the replay sends them (at or below R) and the dispatcher must not again.
            await client.InsertAsync(key, project, "notes", new { title = "logged, not dispatched" });
            await host.RelayOnlyAsync();
            await socket.ResumeAsync(ready.Cursor(), ("notes", "db.default.notes"));
            Assert.Equal("logged, not dispatched", await socket.ExpectTitleAsync());
            await socket.ExpectResumedAsync(null, 1);

            await host.DeliverAsync();
            await client.InsertAsync(key, project, "notes", new { title = "above R" });
            await host.DeliverAsync();
            Assert.Equal("above R", await socket.ExpectTitleAsync());
            await socket.ExpectNothingAsync();
        }
    }

    // covers: AC-2, AC-3
    [Fact]
    public async Task A_resume_takes_the_subscribe_rules_per_entry_and_a_malformed_one_subscribes_nothing()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var (_, noDatabase) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead], "No database");
        var (_, withDatabase) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Database");
        await host.StartRealtimeAsync();

        var (socket, ready) = await host.SignedInAsync(project, null);
        await using (socket)
        {
            var cursor = ready.Cursor();
            foreach (var (message, field) in new (object Message, string Field)[]
            {
                (new { type = "resume", subscriptions = new[] { new { id = "a", channel = "db.default.notes" } } }, "cursor"),
                (new { type = "resume", cursor = 7, subscriptions = new[] { new { id = "a", channel = "db.default.notes" } } }, "cursor"),
                (new { type = "resume", cursor = "rsm_" + new string('A', 200), subscriptions = new[] { new { id = "a", channel = "db.default.notes" } } }, "cursor"),
                (new { type = "resume", cursor }, "subscriptions"),
                (new { type = "resume", cursor, subscriptions = Array.Empty<object>() }, "subscriptions"),
                (new { type = "resume", cursor, subscriptions = new object[] { "db.default.notes" } }, "subscriptions"),
                (new { type = "resume", cursor, subscriptions = new { id = "a", channel = "db.default.notes" } }, "subscriptions"),
            })
            {
                await socket.SendAsync(message);
                var error = await socket.ExpectErrorAsync("realtime.message_invalid");
                Assert.Equal(field, error.GetProperty("field").GetString());
            }

            await socket.SendAsync(new { type = "resume", cursor, subscriptions = Enumerable.Range(0, 101).Select(i => new { id = $"s{i}", channel = "db.default.notes" }).ToArray() });
            Assert.Equal("subscriptions", (await socket.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());

            // Each entry answers like subscribe; a room is refused; a repeated id is refused; the cursor still verifies.
            await socket.SendAsync(new
            {
                type = "resume",
                cursor,
                subscriptions = new object[]
                {
                    new { id = "notes", channel = "db.default.notes", filter = new { title = "kept" } },
                    new { id = "room", channel = "presence.lobby" },
                    new { id = "notes", channel = "db.default.notes" },
                    new { id = "missing", channel = "db.default.missing" },
                    new { id = "bad id!", channel = "db.default.notes" },
                },
            });
            Assert.Equal("notes", (await socket.ExpectAsync("subscribed")).GetProperty("id").GetString());
            var room = await socket.ExpectErrorAsync("realtime.message_invalid");
            Assert.Equal(("room", "channel"), (room.GetProperty("id").GetString(), room.GetProperty("field").GetString()));
            Assert.Equal("notes", (await socket.ExpectErrorAsync("realtime.subscription_exists")).GetProperty("id").GetString());
            Assert.Equal("missing", (await socket.ExpectErrorAsync("realtime.channel_not_found")).GetProperty("id").GetString());
            await socket.ExpectErrorAsync("realtime.message_invalid");
            await socket.ExpectResumedAsync(null, 0);

            // Once only, and never after a subscribe.
            await socket.SendAsync(new { type = "resume", cursor, subscriptions = new[] { new { id = "again", channel = "db.default.notes" } } });
            Assert.Equal("type", (await socket.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());

            // The filter narrows live events too.
            await client.InsertAsync(key, project, "notes", new { title = "dropped" });
            await client.InsertAsync(key, project, "notes", new { title = "kept" });
            await host.DeliverAsync();
            Assert.Equal("kept", await socket.ExpectTitleAsync());
            await socket.ExpectNothingAsync();
        }

        var (subscribedFirst, _) = await host.SignedInAsync(project, null);
        await using (subscribedFirst)
        {
            await subscribedFirst.SubscribeAsync("notes", "db.default.notes");
            await subscribedFirst.SendAsync(new { type = "resume", cursor = ready.Cursor(), subscriptions = new[] { new { id = "more", channel = "db.default.notes" } } });
            Assert.Equal("type", (await subscribedFirst.ExpectErrorAsync("realtime.message_invalid")).GetProperty("field").GetString());
        }

        // A key replays with database.read; without it the entry is refused and the replay is empty but complete.
        await client.InsertAsync(key, project, "notes", new { title = "for keys" });
        await host.DeliverAsync();
        foreach (var (token, expected) in new[] { (withDatabase, 1), (noDatabase, 0) })
        {
            var (asKey, keyReady) = await host.SignedInAsync(project, token);
            await asKey.DisposeAsync();

            var (again, _) = await host.SignedInAsync(project, token);
            await using (again)
            {
                await client.InsertAsync(key, project, "notes", new { title = "while the key was away" });
                await host.DeliverAsync();
                await again.SendAsync(new { type = "resume", cursor = keyReady.Cursor(), subscriptions = new[] { new { id = "notes", channel = "db.default.notes" } } });
                if (expected == 1)
                {
                    await again.ExpectAsync("subscribed");
                    Assert.Equal("while the key was away", await again.ExpectTitleAsync());
                }
                else
                {
                    Assert.Equal("notes", (await again.ExpectErrorAsync("realtime.channel_forbidden")).GetProperty("id").GetString());
                }

                await again.ExpectResumedAsync(null, expected);
            }
        }
    }

    // covers: AC-8
    [Fact]
    public async Task The_window_the_head_the_clock_the_frame_bound_and_the_slots_hold()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:ResumeMaxEvents"] = "2",
            ["Realtime:MaxConcurrentResumes"] = "1",
            ["Realtime:ResumeQueueTimeout"] = "00:00:00",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();
        var head = await host.HeadAsync();
        var now = DateTimeOffset.UtcNow;

        foreach (var (cursor, reason) in new[]
        {
            (host.GuestCursor(project, head, now.AddMinutes(-3)), "realtime.resume_expired"),
            (host.GuestCursor(project, head + 1_000, now), "realtime.resume_invalid"),
            (host.GuestCursor(project, head, now.AddMinutes(2)), "realtime.resume_invalid"),
            (host.GuestCursor(project, head, now.AddSeconds(-30)), null),
        })
        {
            var (socket, _) = await host.SignedInAsync(project, null);
            await using (socket)
            {
                await socket.ResumeAsync(cursor, ("notes", "db.default.notes"));
                await socket.ExpectResumedAsync(reason);
            }
        }

        // More frames than ResumeMaxEvents: nothing replayed, the entry live.
        var start = await host.HeadAsync();
        for (var i = 0; i < 3; i++)
        {
            await client.InsertAsync(key, project, "notes", new { title = $"row {i}" });
        }

        await host.DeliverAsync();
        var (many, _) = await host.SignedInAsync(project, null);
        await using (many)
        {
            await many.ResumeAsync(host.GuestCursor(project, start, DateTimeOffset.UtcNow), ("notes", "db.default.notes"));
            await many.ExpectResumedAsync("realtime.resume_expired");
            await client.InsertAsync(key, project, "notes", new { title = "live after expired" });
            await host.DeliverAsync();
            Assert.Equal("live after expired", await many.ExpectTitleAsync());
        }

        // Every slot taken: unavailable at once (queue timeout 0), the entry still live.
        var gate = host.Services.GetRequiredService<ResumeGate>();
        Assert.True(await gate.TryEnterAsync(Cancel));
        try
        {
            var (waiting, _) = await host.SignedInAsync(project, null);
            await using (waiting)
            {
                await waiting.ResumeAsync(host.GuestCursor(project, await host.HeadAsync(), DateTimeOffset.UtcNow), ("notes", "db.default.notes"));
                await waiting.ExpectResumedAsync("realtime.resume_unavailable");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // covers: AC-12
    [Fact]
    public async Task A_resume_reports_its_outcome_and_logs_no_cursor_and_writes_nothing()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.realtime.resume", StringComparison.Ordinal) || instrument.Name == "orvano.realtime.events.replayed")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measured.Add(instrument.Name));
        listener.Start();

        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Logging:LogLevel:Orvano.Modules.Realtime"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();
        var (socket, ready) = await host.SignedInAsync(project, null);
        var cursor = ready.Cursor();
        await socket.DisposeAsync();
        await client.InsertAsync(key, project, "notes", new { title = "missed" });
        await host.DeliverAsync();
        var before = await TenancyTestHelpers.ColumnAsync(owner, "SELECT count(*)::text FROM core.outbox_events", Cancel);

        var (resumed, _) = await host.SignedInAsync(project, null);
        await using (resumed)
        {
            await resumed.ResumeAsync(cursor, ("notes", "db.default.notes"));
            Assert.Equal("missed", await resumed.ExpectTitleAsync());
            var after = await resumed.ExpectResumedAsync(null, 1);

            // The log line and the measurements are written after the flush, so wait for them.
            await PipelineTestHost.WaitUntilAsync(() => host.Logs.Entries.Any(e => e.Level == LogLevel.Debug && e.Message.Contains("resumed: complete, 1 events replayed", StringComparison.Ordinal))
                && measured.Contains("orvano.realtime.resume.duration"), TimeSpan.FromSeconds(10), "the resume log line and measurements");
            var everything = string.Join('\n', host.Logs.Entries.Select(e => e.Message + " " + e.Exception)) + string.Join('\n', measured);
            Assert.DoesNotContain("rsm_", everything, StringComparison.Ordinal);
            Assert.DoesNotContain(after, everything, StringComparison.Ordinal);
        }

        Assert.Equal(before, await TenancyTestHelpers.ColumnAsync(owner, "SELECT count(*)::text FROM core.outbox_events", Cancel));
        Assert.Contains(measured, m => m == "orvano.realtime.resumes outcome=complete");
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.events.replayed", StringComparison.Ordinal));
    }
}
