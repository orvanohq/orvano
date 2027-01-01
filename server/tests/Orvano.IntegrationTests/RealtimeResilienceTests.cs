using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orvano.Contracts;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0042, AC-16 to AC-18: backpressure, the dispatcher's resets, the clean stop and log silence.</summary>
public sealed class RealtimeResilienceTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"]);

    // covers: AC-16
    [Fact]
    public async Task A_client_that_stops_reading_is_closed_and_never_delays_the_others()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:SendQueueMessages"] = "10" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();

        var (reader, _) = await host.SignedInAsync(project, null);
        await using (reader)
        {
            await reader.SubscribeAsync("notes", "db.default.notes");
            var stuck = new ScriptedWebSocket();
            var run = await RunScriptedAsync(host, project, stuck);
            stuck.Send(new { type = "auth" });
            Assert.Equal("ready", (await stuck.NextAsync()).GetProperty("type").GetString());
            stuck.Send(new { type = "subscribe", id = "notes", channel = "db.default.notes" });
            Assert.Equal("subscribed", (await stuck.NextAsync()).GetProperty("type").GetString());
            stuck.Stall();

            // Five rounds of five: the reader drains each round, while the stalled queue fills past its 10 and closes.
            for (var round = 0; round < 5; round++)
            {
                for (var i = 0; i < 5; i++)
                {
                    await client.InsertAsync(key, project, "notes", new { title = $"note {(round * 5) + i}" });
                }

                await host.DeliverAsync();
                for (var i = 0; i < 5; i++)
                {
                    var (_, row) = await reader.ExpectEventAsync();
                    Assert.Equal($"note {(round * 5) + i}", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
                }

                await stuck.SendStuck.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            }

            // The stalled send holds its connection until the grace runs out, then the socket is cut.
            await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            Assert.True(stuck.Aborted);
            Assert.Equal(1, host.Connections().Count);
        }
    }

    // covers: AC-17
    [Fact]
    public async Task A_log_trimmed_past_the_dispatcher_or_a_head_below_it_closes_every_socket_with_4011()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();
        var cursors = await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM core.event_cursors", Cancel);

        var (first, _) = await host.SignedInAsync(project, null);
        await using (first)
        {
            await first.SubscribeAsync("notes", "db.default.notes");
            var position = host.Dispatcher().Position;
            for (var i = 0; i < 3; i++)
            {
                await client.InsertAsync(key, project, "notes", new { title = $"lost {i}" });
            }

            await host.Services.GetRequiredService<Orvano.Infrastructure.Events.OutboxRelayService>().RelayOnceAsync(Cancel);
            await ExecuteAsync(postgres.SuperuserFor(owner), "DELETE FROM core.events WHERE position <= $1", Cancel, position + 2);
            await host.DeliverAsync();

            await first.ExpectErrorAsync("realtime.restarting");
            Assert.Equal(4011, await first.ExpectCloseAsync());
        }

        var (second, _) = await host.SignedInAsync(project, null);
        await using (second)
        {
            await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.event_log_state SET last_position = last_position - 1", Cancel);
            await host.DeliverAsync();
            await second.ExpectErrorAsync("realtime.restarting");
            Assert.Equal(4011, await second.ExpectCloseAsync());
        }

        // The dispatcher holds no bookmark.
        Assert.Equal(cursors, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM core.event_cursors", Cancel));
    }

    // covers: AC-17
    [Fact]
    public async Task A_dispatcher_that_takes_its_place_at_the_head_closes_who_joined_before_it_and_keeps_no_rules()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var writer = await client.SignedInUserAsync(key, project, Cancel);
        var reader = await client.SignedInUserAsync(key, project, Cancel);
        await host.Services.GetRequiredService<Orvano.Infrastructure.Events.OutboxRelayService>().RelayOnceAsync(Cancel);

        // No round has run, so the dispatcher has no place in the log yet. The second socket never leaves: it holds the
        // project's entry, and with it the rules the first one's subscribe read.
        Assert.Equal(-1, host.Dispatcher().Position);
        var (early, _) = await host.SignedInAsync(project, null);
        await using (early)
        {
            await early.SubscribeAsync("notes", "db.default.notes");
            var stuck = new ScriptedWebSocket();
            await RunScriptedAsync(host, project, stuck);
            stuck.Send(new { type = "auth" });
            Assert.Equal("ready", (await stuck.NextAsync()).GetProperty("type").GetString());
            stuck.Stall();

            // The rules change and a row lands before the first round, which starts at the head and so reads neither.
            await client.MigrateAsync(admin, project, SetRules("notes", read: ["owner"], create: ["users"]));
            await client.InsertAsync(writer.AccessToken, project, "notes", new { title = "in the gap" });
            await host.DeliverAsync();

            await early.ExpectErrorAsync("realtime.restarting");
            Assert.Equal(4011, await early.ExpectCloseAsync());

            // Whoever joins now is checked against the rules of now.
            var (late, _) = await host.SignedInAsync(project, reader.AccessToken);
            await using (late)
            {
                await late.SubscribeAsync("notes", "db.default.notes");
                await client.InsertAsync(writer.AccessToken, project, "notes", new { title = "the writer's own" });
                await host.DeliverAsync();
                await late.ExpectNothingAsync();
            }

            stuck.Abort();
        }
    }

    // covers: AC-17
    [Fact]
    public async Task An_event_that_cannot_be_dispatched_closes_its_own_project_with_4011_and_the_stream_goes_on()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (broken, brokenKey) = await client.NotesProjectAsync(admin, AnyNotes);
        var (healthy, healthyKey) = await client.NotesProjectAsync(admin, AnyNotes, "Healthy");
        await host.StartRealtimeAsync();

        var (first, _) = await host.SignedInAsync(broken, null);
        var (second, _) = await host.SignedInAsync(healthy, null);
        await using (first)
        await using (second)
        {
            await first.SubscribeAsync("notes", "db.default.notes");
            await second.SubscribeAsync("notes", "db.default.notes");
            await client.InsertAsync(brokenKey, broken, "notes", new { title = "unreadable" });
            await client.InsertAsync(healthyKey, healthy, "notes", new { title = "fine" });
            await host.Services.GetRequiredService<Orvano.Infrastructure.Events.OutboxRelayService>().RelayOnceAsync(Cancel);
            await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.events SET payload = '{\"table\": 5}' WHERE payload->'row'->>'title' = 'unreadable'", Cancel);

            await host.DeliverAsync();

            await first.ExpectErrorAsync("realtime.restarting");
            Assert.Equal(4011, await first.ExpectCloseAsync());
            var (_, row) = await second.ExpectEventAsync();
            Assert.Equal("fine", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        }
    }

    // covers: AC-18
    [Fact]
    public async Task A_clean_stop_closes_with_1001_and_no_log_line_holds_a_token_filter_or_row()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        await host.StartRealtimeAsync();

        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        var (asKey, _) = await host.SignedInAsync(project, watcher);
        await using (asUser)
        await using (asKey)
        {
            await asUser.SubscribeAsync("mine", "db.default.notes", new Dictionary<string, object> { ["title"] = "filter-secret-value" });
            await asKey.SubscribeAsync("all", "db.default.notes");
            await client.InsertAsync(key, project, "notes", new { title = "row-secret-value" });
            await host.DeliverAsync();
            await asKey.ExpectEventAsync();

            await using var refused = await host.ConnectAsync(project);
            await refused.SendAsync(new { type = "auth", token = "ork_" + new string('7', 48) });
            await refused.ExpectErrorAsync("api_key.invalid");

            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            Assert.Equal(1001, await asUser.ExpectCloseAsync());
            Assert.Equal(1001, await asKey.ExpectCloseAsync());
        }

        var logged = string.Join('\n', host.Logs.Entries.Select(e => e.Message + " " + e.Exception));
        foreach (var secret in new[] { user.AccessToken, watcher, "ork_" + new string('7', 48), "filter-secret-value", "row-secret-value" })
        {
            Assert.DoesNotContain(secret, logged, StringComparison.Ordinal);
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
}
