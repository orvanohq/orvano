using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orvano.Contracts;
using Orvano.Modules.Realtime;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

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
            var (_, run) = await RunScriptedAsync(host, project, stuck);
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

    // covers: AC-11, AC-16 (any close cuts a socket whose client stopped reading)
    [Fact]
    public async Task A_revoked_key_whose_client_stopped_reading_is_cut_after_the_grace()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var (body, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        await host.StartRealtimeAsync();

        var stuck = new ScriptedWebSocket();
        var (_, run) = await RunScriptedAsync(host, project, stuck);
        stuck.Send(new { type = "auth", token = watcher });
        Assert.Equal("ready", (await stuck.NextAsync()).GetProperty("type").GetString());
        stuck.Send(new { type = "subscribe", id = "notes", channel = "db.default.notes" });
        Assert.Equal("subscribed", (await stuck.NextAsync()).GetProperty("type").GetString());
        stuck.Stall();
        await client.InsertAsync(key, project, "notes", new { title = "never read" });
        await host.DeliverAsync();
        await stuck.SendStuck.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        await RevokeKeyAsync(client, admin, project, body.GetProperty("id").GetString()!);
        await host.DeliverAsync();

        await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        Assert.True(stuck.Aborted);
        Assert.Equal(0, host.Connections().Count);
    }

    // covers: AC-12 (a recheck of a credential the client has renewed since changes nothing)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recheck_of_the_old_token_that_ends_after_a_renew_is_dropped(bool oldTokenExpired)
    {
        var clock = new TimerClock();
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var check = new HeldCheck(host.Services.GetServices<ICredentialCheck>().Single(c => c.Owns(user.AccessToken)));
        var socket = new ScriptedWebSocket();
        var (connection, run) = await RunScriptedAsync(host, project, socket, With(host, [check]));
        socket.Send(new { type = "auth", token = user.AccessToken });
        Assert.Equal("ready", (await socket.NextAsync()).GetProperty("type").GetString());

        // The recheck of the first token is held: before it is read (so it finds the token expired), or after it passed.
        check.Hold(user.AccessToken, beforeTheCheck: oldTokenExpired);
        var recheck = connection.RecheckOnceAsync();
        await check.Held.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        clock.Advance(TimeSpan.FromMinutes(5));
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        socket.Send(new { type = "auth", token = refreshed.GetProperty("access_token").GetString() });
        var renewed = await socket.NextAsync();
        Assert.Equal("ready", renewed.GetProperty("type").GetString());
        var expiry = renewed.GetProperty("expires_at").GetDateTimeOffset();
        Assert.Equal(clock.GetUtcNow().AddMinutes(15), expiry);
        if (oldTokenExpired)
        {
            clock.Advance(TimeSpan.FromMinutes(12));
        }

        check.Release();
        await recheck.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        Assert.Equal(expiry, connection.Caller!.ExpiresAt);
        socket.Send(new { type = "ping" });
        Assert.Equal("pong", (await socket.NextAsync()).GetProperty("type").GetString());
        socket.Abort();
        await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
    }

    // covers: AC-12 (an expiry past the longest timer still ends the connection on time)
    [Fact]
    public async Task A_key_that_expires_in_90_days_keeps_its_connection_until_then()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, AnyNotes);
        var clock = new TimerClock(DateTimeOffset.UtcNow);
        var (_, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead], "Watcher", clock.GetUtcNow().AddDays(90));
        await host.StartRealtimeAsync();

        // Only the connection runs on this clock, so its expiry timer alone can end it.
        var socket = new ScriptedWebSocket();
        var (_, run) = await RunScriptedAsync(host, project, socket, With(host, time: clock));
        socket.Send(new { type = "auth", token = watcher });
        Assert.Equal("ready", (await socket.NextAsync()).GetProperty("type").GetString());

        clock.Advance(TimeSpan.FromDays(89));
        socket.Send(new { type = "ping" });
        Assert.Equal("pong", (await socket.NextAsync()).GetProperty("type").GetString());

        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal("realtime.token_expired", (await socket.NextAsync()).GetProperty("code").GetString());
        await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
    }

    // covers: AC-20 (the connections gauge returns to zero for every caller kind)
    [Fact]
    public async Task A_key_revoked_while_it_is_checked_leaves_the_connections_gauge_at_zero()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, AnyNotes);
        var (body, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead], "Watcher");
        await host.StartRealtimeAsync();

        // Its own meter, so the sums hold this connection alone.
        await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = meters.GetRequiredService<IMeterFactory>();
        var gauge = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.realtime.connections" && ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => gauge.AddOrUpdate((string)tags[0].Value!, value, (_, sum) => sum + value));
        listener.Start();

        var check = new HeldCheck(host.Services.GetServices<ICredentialCheck>().Single(c => c.Owns(watcher)));
        check.Hold(watcher, beforeTheCheck: false);
        var socket = new ScriptedWebSocket();
        var (_, run) = await RunScriptedAsync(host, project, socket, With(host, [check], metrics: new RealtimeMetrics(factory)));
        socket.Send(new { type = "auth", token = watcher });
        await check.Held.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        await RevokeKeyAsync(client, admin, project, body.GetProperty("id").GetString()!);
        await host.DeliverAsync();
        check.Release();

        Assert.Equal("realtime.credential_revoked", (await socket.NextAsync()).GetProperty("code").GetString());
        await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        Assert.Contains("pending", gauge.Keys);
        Assert.All(gauge, pair => Assert.Equal((pair.Key, 0L), (pair.Key, pair.Value)));
    }

    // covers: AC-5, spec 0046 AC-3 (a subscribe and a resume's entry wait at most RulesLoadTimeout for the rules)
    [Fact]
    public async Task A_subscribe_whose_rules_do_not_load_in_time_answers_restarting_and_keeps_the_connection()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:RulesLoadTimeout"] = "00:00:00.5" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();

        var socket = new ScriptedWebSocket();
        var (_, run) = await RunScriptedAsync(host, project, socket, With(host, schemas: new StalledSchemas()));
        socket.Send(new { type = "auth" });
        var ready = await socket.NextAsync();

        socket.Send(new { type = "subscribe", id = "live", channel = "db.default.notes" });
        var refused = await socket.NextAsync();
        Assert.Equal(("error", "realtime.restarting", "live"),
            (refused.GetProperty("type").GetString(), refused.GetProperty("code").GetString(), refused.GetProperty("id").GetString()));

        socket.Send(new
        {
            type = "resume",
            cursor = ready.GetProperty("cursor").GetString(),
            subscriptions = new[] { new { id = "again", channel = "db.default.notes" } },
        });
        refused = await socket.NextAsync();
        Assert.Equal(("error", "realtime.restarting", "again"),
            (refused.GetProperty("type").GetString(), refused.GetProperty("code").GetString(), refused.GetProperty("id").GetString()));
        Assert.Equal("resumed", (await socket.NextAsync()).GetProperty("type").GetString());

        socket.Send(new { type = "ping" });
        Assert.Equal("pong", (await socket.NextAsync()).GetProperty("type").GetString());
        socket.Abort();
        await run.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
    }

    private static async Task RevokeKeyAsync(HttpClient client, TestSession admin, string project, string keyId)
    {
        using var response = await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{keyId}", admin, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // The host's own connection services with some of them replaced.
    private static ConnectionServices With(OrvanoAppFactory host, ICredentialCheck[]? checks = null, ISchemaOverview? schemas = null, RealtimeMetrics? metrics = null,
        TimeProvider? time = null) =>
        ActivatorUtilities.CreateInstance<ConnectionServices>(host.Services, [.. new object?[] { checks, schemas, metrics, time }.OfType<object>()]);

    // Runs a connection over a scripted socket the way the endpoint does, after the upgrade.
    private static async Task<(RealtimeConnection Connection, Task Run)> RunScriptedAsync(OrvanoAppFactory host, string project, ScriptedWebSocket socket,
        ConnectionServices? services = null)
    {
        var summary = await host.Services.GetRequiredService<IProjectDirectory>().FindAsync(ProjectId.Parse(project, null), Cancel);
        var connection = new RealtimeConnection(summary!, null, services ?? host.Services.GetRequiredService<ConnectionServices>());
        Assert.Equal(SlotRefusal.None, host.Connections().TryOpen(connection));
        connection.Attach(socket);
        return (connection, Task.Run(() => connection.RunAsync(CancellationToken.None), CancellationToken.None));
    }

    /// <summary>The real check, which waits for <see cref="Release"/> on one credential once <see cref="Hold"/> ran.</summary>
    private sealed class HeldCheck(ICredentialCheck inner) : ICredentialCheck
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile string? _credential;
        private volatile bool _before;

        /// <summary>Ends once the check waits.</summary>
        public Task Held => _held.Task;

        public void Hold(string credential, bool beforeTheCheck)
        {
            _before = beforeTheCheck;
            _credential = credential;
        }

        public void Release() => _release.TrySetResult();

        public bool Owns(string credential) => inner.Owns(credential);

        public async Task<CredentialCheckResult> CheckAsync(string credential, ProjectId projectId, IPAddress? clientIp, CancellationToken cancellationToken)
        {
            var hold = credential == _credential;
            if (hold && _before)
            {
                await WaitAsync(cancellationToken);
            }

            var result = await inner.CheckAsync(credential, projectId, clientIp, cancellationToken);
            if (hold && !_before)
            {
                await WaitAsync(cancellationToken);
            }

            return result;
        }

        private Task WaitAsync(CancellationToken cancellationToken)
        {
            _held.TrySetResult();
            return _release.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>A schema read that never answers, like a database that stalls.</summary>
    private sealed class StalledSchemas : ISchemaOverview
    {
        public async Task<IReadOnlyList<DatabaseSummary>> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        }
    }
}
