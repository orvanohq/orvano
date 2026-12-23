using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0042, AC-10 to AC-13: the account channel, endings, expiry and renew, and labels and rules in log order.</summary>
public sealed class RealtimeControlTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Pro = ["pro"];

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-10
    [Fact]
    public async Task The_account_channel_carries_only_the_users_own_events_and_hides_other_session_ids()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asA)
        await using (asB)
        {
            await asA.SubscribeAsync("me", "account");
            await asB.SubscribeAsync("me", "account");

            await JsonAsync(await client.UpdateUserAsync(key, project, a.UserId, new { labels = Pro }, Cancel), HttpStatusCode.OK, Cancel);
            var second = UserOf(await client.StartSessionAsync(key, project, a.UserId, Cancel));
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", second.AccessToken, project), Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", a.AccessToken, project), Cancel)).StatusCode);
            await host.DeliverAsync();

            var (ids, updated) = await asA.ExpectEventAsync();
            Assert.Equal(["me"], ids);
            Assert.Equal("user.updated", updated.GetProperty("type").GetString());
            Assert.Equal(["pro"], updated.GetProperty("data").GetProperty("labels").EnumerateArray().Select(l => l.GetString()));

            foreach (var (type, current) in new[] { ("user_session.created", false), ("user_session.ended", false), ("user_session.ended", true) })
            {
                var (_, session) = await asA.ExpectEventAsync();
                Assert.Equal(type, session.GetProperty("type").GetString());
                var data = session.GetProperty("data");
                Assert.False(data.TryGetProperty("session_id", out _));
                Assert.Equal(current, data.GetProperty("current").GetBoolean());
                Assert.Equal(a.UserId, data.GetProperty("user_id").GetString());
            }

            // A's own session ending is delivered first, then ends the connection at that place.
            await asA.ExpectErrorAsync("realtime.session_ended");
            Assert.Equal(4001, await asA.ExpectCloseAsync());
            await asB.ExpectNothingAsync();
        }
    }

    // covers: AC-11
    [Fact]
    public async Task Each_ending_closes_its_connection_with_its_code_before_any_later_row()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var (revokedBody, revokedKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        var (agentBody, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "database.read"]);
        var signedOut = await client.SignedInUserAsync(key, project, Cancel);
        var blocked = await client.SignedInUserAsync(key, project, Cancel);
        var deleted = await client.SignedInUserAsync(key, project, Cancel);
        var oldKid = await client.SignedInUserAsync(key, project, Cancel);
        var rotate = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var firstKey = rotate.GetProperty("data")[0].GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel);
        var steady = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var sockets = new Dictionary<string, RealtimeClient>();
        foreach (var (name, token) in new[]
        {
            ("signed out", signedOut.AccessToken), ("blocked", blocked.AccessToken), ("deleted", deleted.AccessToken), ("old kid", oldKid.AccessToken),
            ("key", revokedKey), ("agent", agent), ("steady", steady.AccessToken), ("guest", null),
        })
        {
            var (socket, _) = await host.SignedInAsync(project, token);
            await socket.SubscribeAsync("notes", "db.default.notes");
            sockets[name] = socket;
        }

        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", signedOut.AccessToken, project), Cancel)).StatusCode);
            await JsonAsync(await client.UpdateUserAsync(key, project, blocked.UserId, new { blocked = true }, Cancel), HttpStatusCode.OK, Cancel);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{deleted.UserId}", key, project), Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{firstKey}", admin, project), Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revokedBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{agentBody.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
            await client.InsertAsync(key, project, "notes", new { title = "after every ending" });
            await host.DeliverAsync();

            foreach (var (name, code) in new[]
            {
                ("signed out", "realtime.session_ended"), ("blocked", "realtime.session_ended"), ("deleted", "realtime.session_ended"),
                ("old kid", "realtime.credential_revoked"), ("key", "realtime.credential_revoked"), ("agent", "realtime.credential_revoked"),
            })
            {
                var first = await sockets[name].ReceiveAsync();
                Assert.True(first?.GetProperty("type").GetString() == "error", $"{name}: {first}");
                Assert.Equal((name, code), (name, first!.Value.GetProperty("code").GetString()));
                Assert.Equal((name, 4001), (name, await sockets[name].ExpectCloseAsync()));
            }

            foreach (var name in new[] { "steady", "guest" })
            {
                var (_, row) = await sockets[name].ExpectEventAsync();
                Assert.Equal("after every ending", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            }

            await host.WaitForConnectionsAsync(2);

            // Deleting the project ends what is left with 4004.
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
            await host.DeliverAsync();
            foreach (var name in new[] { "steady", "guest" })
            {
                await sockets[name].ExpectErrorAsync("realtime.project_gone");
                Assert.Equal(4004, await sockets[name].ExpectCloseAsync());
            }
        }
        finally
        {
            foreach (var socket in sockets.Values)
            {
                await socket.DisposeAsync();
            }
        }
    }

    // covers: AC-12
    [Fact]
    public async Task A_token_expires_on_the_socket_unless_renewed_and_a_key_roll_moves_the_close()
    {
        var clock = new TimerClock();
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (keyBody, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        await host.StartRealtimeAsync();

        var (asUser, ready) = await host.SignedInAsync(project, user.AccessToken);
        var (asKey, keyReady) = await host.SignedInAsync(project, watcher);
        await using (asUser)
        await using (asKey)
        {
            Assert.Equal(clock.GetUtcNow().AddMinutes(15), ready.GetProperty("expires_at").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, keyReady.GetProperty("expires_at").ValueKind);

            clock.Advance(TimeSpan.FromMinutes(14));
            var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
            await asUser.SendAsync(new { type = "auth", token = refreshed.GetProperty("access_token").GetString() });
            var renewed = await asUser.ExpectAsync("ready");
            Assert.Equal(clock.GetUtcNow().AddMinutes(15), renewed.GetProperty("expires_at").GetDateTimeOffset());

            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{keyBody.GetProperty("id").GetString()}/roll", admin, project,
                new { grace_period_seconds = 300 }), Cancel), HttpStatusCode.Created, Cancel);
            await host.DeliverAsync();

            clock.Advance(TimeSpan.FromMinutes(2));
            await asUser.ExpectNothingAsync();
            await asKey.ExpectNothingAsync();

            clock.Advance(TimeSpan.FromMinutes(4));
            await asKey.ExpectErrorAsync("realtime.token_expired");
            Assert.Equal(4001, await asKey.ExpectCloseAsync());
            await asUser.ExpectNothingAsync();

            clock.Advance(TimeSpan.FromMinutes(10));
            await asUser.ExpectErrorAsync("realtime.token_expired");
            Assert.Equal(4001, await asUser.ExpectCloseAsync());
        }
    }

    // covers: AC-13
    [Fact]
    public async Task Labels_take_effect_in_log_order_without_reconnecting()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner", "label:pro"], create: ["users"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (socket, _) = await host.SignedInAsync(project, a.AccessToken);
        await using (socket)
        {
            await socket.SubscribeAsync("notes", "db.default.notes");
            await client.InsertAsync(key, project, "notes", new { title = "before" });
            await JsonAsync(await client.UpdateUserAsync(key, project, a.UserId, new { labels = Pro }, Cancel), HttpStatusCode.OK, Cancel);
            await client.InsertAsync(key, project, "notes", new { title = "while pro" });
            await JsonAsync(await client.UpdateUserAsync(key, project, a.UserId, new { labels = Array.Empty<string>() }, Cancel), HttpStatusCode.OK, Cancel);
            await client.InsertAsync(key, project, "notes", new { title = "after" });
            await host.DeliverAsync();

            var (_, row) = await socket.ExpectEventAsync();
            Assert.Equal("while pro", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            await socket.ExpectNothingAsync();
        }
    }

    // covers: AC-13
    [Fact]
    public async Task A_rules_change_takes_effect_and_a_dropped_or_closed_table_ends_its_subscriptions()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"], create: ["users"]));
        await client.MigrateAsync(admin, project, CreateTable("drafts"), AddColumn("drafts", "title", "text"), SetRules("drafts", read: ["any"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (socket, _) = await host.SignedInAsync(project, a.AccessToken);
        var (guest, _) = await host.SignedInAsync(project, null);
        await using (socket)
        await using (guest)
        {
            await socket.SubscribeAsync("notes", "db.default.notes");
            await socket.SubscribeAsync("drafts", "db.default.drafts");
            await guest.SubscribeAsync("drafts", "db.default.drafts");

            await client.InsertAsync(b.AccessToken, project, "notes", new { title = "b's, under owner" });
            await client.MigrateAsync(admin, project, SetRules("notes", read: ["users"]));
            await client.InsertAsync(b.AccessToken, project, "notes", new { title = "b's, under users" });
            await host.DeliverAsync();

            var (_, row) = await socket.ExpectEventAsync();
            Assert.Equal("b's, under users", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            await socket.ExpectNothingAsync();

            // Closing drafts (empty read rules) ends every subscription under rules to it.
            await client.MigrateAsync(admin, project, SetRules("drafts", read: []));
            await host.DeliverAsync();
            foreach (var closed in new[] { socket, guest })
            {
                var gone = await closed.ExpectAsync("unsubscribed");
                Assert.Equal(("drafts", "realtime.channel_gone"), (gone.GetProperty("id").GetString(), gone.GetProperty("reason").GetString()));
            }

            await client.MigrateAsync(admin, project, Op("drop_table", "notes"));
            await host.DeliverAsync();
            var dropped = await socket.ExpectAsync("unsubscribed");
            Assert.Equal(("notes", "realtime.channel_gone"), (dropped.GetProperty("id").GetString(), dropped.GetProperty("reason").GetString()));
            await socket.ExpectNothingAsync();
            await guest.ExpectNothingAsync();
        }
    }

    // covers: AC-11, AC-12
    [Fact]
    public async Task The_recheck_ends_a_session_that_ended_without_an_event()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var steady = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (gone, _) = await host.SignedInAsync(project, user.AccessToken);
        var (kept, _) = await host.SignedInAsync(project, steady.AccessToken);
        await using (gone)
        await using (kept)
        {
            // Test only: the row goes with no user_session.ended, so only the recheck can notice.
            await TenancyTestHelpers.ExecuteAsync(postgres.SuperuserFor(owner), "DELETE FROM auth.user_sessions WHERE id = $1", Cancel,
                Orvano.Wire.Ids.UserSessionId.Parse(user.SessionId, null).Value);
            foreach (var connection in host.Connections().All())
            {
                await connection.RecheckOnceAsync();
            }

            await gone.ExpectErrorAsync("realtime.session_ended");
            Assert.Equal(4001, await gone.ExpectCloseAsync());
            await kept.ExpectNothingAsync();
        }
    }
}
