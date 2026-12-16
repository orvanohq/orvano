using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Modules.Realtime.Inspector;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.InspectorTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0050: the live event inspector. The thread (an operator view past the table rules, with its audit row), the
/// filters, the gaps and the limits.
/// </summary>
public sealed class RealtimeInspectorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-3, AC-4, AC-6
    [Fact]
    public async Task A_developer_sees_a_row_no_guest_may_read_and_the_start_is_audited()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]));
        await host.StartRealtimeAsync();

        var opened = await JsonAsync(await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, OpenPath, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var cursor = opened.GetProperty("cursor").GetString()!;
        Assert.StartsWith("ins_", cursor, StringComparison.Ordinal);
        Assert.Equal(1000, opened.GetProperty("poll_interval_ms").GetInt32());
        Assert.Equal(100, opened.GetProperty("max_events").GetInt32());
        Assert.Equal(TimeSpan.FromHours(1), opened.GetProperty("expires_at").GetDateTimeOffset() - opened.GetProperty("opened_at").GetDateTimeOffset());

        // Nothing yet: an empty page at the head.
        var empty = await client.ReadInspectorAsync(admin, project, cursor);
        Assert.Empty(empty.GetProperty("events").EnumerateArray());
        Assert.True(empty.GetProperty("caught_up").GetBoolean());
        Assert.False(empty.GetProperty("gap").GetBoolean());

        var user = await client.SignedInUserAsync(key, project, Cancel);
        var created = await client.InsertAsync(user.AccessToken, project, "notes", new { title = "private" });
        await host.DeliverAsync();

        var (events, next) = await client.ReadAllAsync(admin, project, empty.GetProperty("cursor").GetString()!);
        Assert.Equal(["user_session.created", "db.row.created"], TypesOf(events));
        var session = events[0];
        Assert.Equal(["account"], Strings(session.GetProperty("channels")));
        Assert.Equal(user.UserId, session.GetProperty("data").GetProperty("user_id").GetString());
        Assert.False(session.GetProperty("data").TryGetProperty("session_id", out _));
        Assert.False(session.GetProperty("data").TryGetProperty("current", out _));

        var row = events[1];
        var id = created.GetProperty("id").GetString()!;
        Assert.StartsWith("evt_", row.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("db.default.notes.created", row.GetProperty("topic").GetString());
        Assert.Equal(["db.default.notes", $"db.default.notes.{id}"], Strings(row.GetProperty("channels")));
        Assert.Equal("private", row.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        Assert.False(row.TryGetProperty("truncated", out _));

        // The cursor moved past them: the next read is empty.
        Assert.Empty((await client.ReadInspectorAsync(admin, project, next)).GetProperty("events").EnumerateArray());

        // One audit row, for the start only, and no event.
        var audit = Assert.Single(await InspectorAuditsAsync(owner, project));
        Assert.Equal("project", audit.TargetType);
        Assert.Equal(project, audit.TargetId);
        Assert.Equal(JsonValueKind.Null, audit.Diff.GetProperty("before").ValueKind);
        Assert.Equal(opened.GetProperty("expires_at").GetDateTimeOffset(), audit.Diff.GetProperty("after").GetProperty("expires_at").GetDateTimeOffset());
        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(0L, await TenancyTestHelpers.ScalarAsync<long>(superuser, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'realtime_inspector%'", Cancel));
    }

    // covers: AC-5
    [Fact]
    public async Task Filters_pick_a_channel_and_types_and_bad_filters_are_refused()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await client.MigrateAsync(admin, project, CreateTable("tasks"), AddColumn("tasks", "title", "text"), SetRules("tasks", read: ["any"], create: ["users"]));
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);

        var user = await client.SignedInUserAsync(key, project, Cancel);
        var n1 = (await client.InsertAsync(user.AccessToken, project, "notes", new { title = "one" })).GetProperty("id").GetString()!;
        await client.InsertAsync(user.AccessToken, project, "notes", new { title = "two" });
        await client.InsertAsync(user.AccessToken, project, "tasks", new { title = "task" });
        await host.DeliverAsync();

        Assert.Equal(["user_session.created", "db.row.created", "db.row.created", "db.row.created"], TypesOf((await client.ReadAllAsync(admin, project, cursor)).Events));
        var notes = (await client.ReadAllAsync(admin, project, cursor, "channel=db.default.notes")).Events;
        Assert.Equal(["one", "two"], notes.Select(e => e.GetProperty("data").GetProperty("row").GetProperty("title").GetString()));
        Assert.Equal("one", Assert.Single((await client.ReadAllAsync(admin, project, cursor, $"channel=db.default.notes.{n1}")).Events).GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        Assert.Equal("user_session.created", Assert.Single((await client.ReadAllAsync(admin, project, cursor, "channel=account")).Events).GetProperty("type").GetString());
        Assert.Equal(3, (await client.ReadAllAsync(admin, project, cursor, "types=db.row.created")).Events.Count);
        Assert.Equal(4, (await client.ReadAllAsync(admin, project, cursor, "types=db.row.created,user_session.created")).Events.Count);
        Assert.Empty((await client.ReadAllAsync(admin, project, cursor, "channel=db.default.tasks&types=db.row.updated")).Events);
        Assert.Empty((await client.ReadAllAsync(admin, project, cursor, "channel=storage.photos")).Events);
        Assert.Empty((await client.ReadAllAsync(admin, project, cursor, "channel=db.default.missing")).Events);

        foreach (var (query, field) in new[]
        {
            ("channel=presence.doc.1", "channel"), ("channel=broadcast.doc", "channel"), ("channel=db.", "channel"), ("channel=db.tasks", "channel"), ("channel=db.default.notes&channel=db.default.tasks", "channel"),
            ("types=db.row.created,db.row.created", "types"), ("types=db.row.moved", "types"), ("types=", "types"), ("types=db.row.created&types=db.row.deleted", "types"),
        })
        {
            var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(admin, project, cursor, query), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("invalid_value", FieldError(refused, field));
        }

        foreach (var query in new[] { "limit=0", "limit=101", "limit=-1" })
        {
            var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(admin, project, cursor, query), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("out_of_range", FieldError(refused, "limit"));
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(ReadRequest(admin, project, cursor, "limit=ten")), Cancel), HttpStatusCode.BadRequest, "request.invalid");

        var missing = await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(admin, project, null), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("required", FieldError(missing, "cursor"));
    }

    // covers: AC-7, AC-8
    [Fact]
    public async Task A_page_stops_at_the_limit_and_the_byte_bound_and_the_next_read_goes_on()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:InspectorMaxReadBytes"] = "65536" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);
        var big = new string('x', 40_000);
        foreach (var title in new[] { big, big, big })
        {
            await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title }), HttpStatusCode.Created);
        }

        await host.DeliverAsync();

        var first = await client.ReadInspectorAsync(admin, project, cursor, "limit=1");
        Assert.Single(first.GetProperty("events").EnumerateArray());
        Assert.False(first.GetProperty("caught_up").GetBoolean());
        var second = await client.ReadInspectorAsync(admin, project, first.GetProperty("cursor").GetString()!);
        Assert.Single(second.GetProperty("events").EnumerateArray()); // two would pass 64 KiB
        Assert.False(second.GetProperty("caught_up").GetBoolean());
        var third = await client.ReadInspectorAsync(admin, project, second.GetProperty("cursor").GetString()!);
        Assert.Single(third.GetProperty("events").EnumerateArray());
        Assert.True(third.GetProperty("caught_up").GetBoolean());
        Assert.Equal(3, (await client.ReadAllAsync(admin, project, cursor)).Events.Count);
    }

    // covers: AC-8
    [Fact]
    public async Task A_read_scans_a_bounded_window_and_another_projects_events_never_show()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:InspectorMaxScan"] = "100" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var (other, otherKey) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]), "Other");
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);
        var otherCursor = await client.OpenInspectorAsync(admin, other);
        for (var i = 0; i < 120; i++)
        {
            await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", otherKey, other, new { title = $"n{i}" }), HttpStatusCode.Created);
        }

        await host.DeliverAsync();

        var first = await client.ReadInspectorAsync(admin, project, cursor);
        Assert.Empty(first.GetProperty("events").EnumerateArray());
        Assert.False(first.GetProperty("caught_up").GetBoolean());
        Assert.False(first.GetProperty("gap").GetBoolean());
        var second = await client.ReadInspectorAsync(admin, project, first.GetProperty("cursor").GetString()!);
        Assert.Empty(second.GetProperty("events").EnumerateArray());
        Assert.True(second.GetProperty("caught_up").GetBoolean());

        // The other project's inspector sees its own 120, a window at a time.
        Assert.Equal(120, (await client.ReadAllAsync(admin, other, otherCursor)).Events.Count);
    }

    // covers: AC-7
    [Fact]
    public async Task A_cursor_left_too_long_or_past_the_trim_skips_with_a_gap_and_an_old_inspector_expires()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:InspectorLifetime"] = "00:05:00",
            ["Realtime:InspectorCatchUp"] = "00:00:30",
        }, clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "skipped" }), HttpStatusCode.Created);
        await host.DeliverAsync();

        clock.Advance(TimeSpan.FromSeconds(31));
        var stale = await client.ReadInspectorAsync(admin, project, cursor);
        Assert.Empty(stale.GetProperty("events").EnumerateArray());
        Assert.True(stale.GetProperty("gap").GetBoolean());
        Assert.True(stale.GetProperty("caught_up").GetBoolean());
        var fresh = stale.GetProperty("cursor").GetString()!;
        var after = await client.ReadInspectorAsync(admin, project, fresh);
        Assert.False(after.GetProperty("gap").GetBoolean());
        Assert.Empty(after.GetProperty("events").EnumerateArray());

        // Trimmed past the cursor: the log's oldest event is above it.
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "a" }), HttpStatusCode.Created);
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "b" }), HttpStatusCode.Created);
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "c" }), HttpStatusCode.Created);
        await host.DeliverAsync();
        var superuser = postgres.SuperuserFor(owner);
        await TenancyTestHelpers.ExecuteAsync(superuser, "DELETE FROM core.events WHERE position < (SELECT max(position) FROM core.events)", Cancel);
        var trimmed = await client.ReadInspectorAsync(admin, project, after.GetProperty("cursor").GetString()!);
        Assert.True(trimmed.GetProperty("gap").GetBoolean());
        Assert.Empty(trimmed.GetProperty("events").EnumerateArray());

        // A cursor past the head (the log was reset under it) skips to the head too.
        var accountId = admin.Body.GetProperty("account").GetProperty("id").GetString()!;
        var ahead = host.ForgeCursor(project, accountId, 1_000_000_000, clock.GetUtcNow(), clock.GetUtcNow());
        var reset = await client.ReadInspectorAsync(admin, project, ahead);
        Assert.True(reset.GetProperty("gap").GetBoolean());

        // The log trimmed empty (no tail): a cursor below the head skips too.
        var beforeEmpty = trimmed.GetProperty("cursor").GetString()!;
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "d" }), HttpStatusCode.Created);
        await host.DeliverAsync();
        await TenancyTestHelpers.ExecuteAsync(superuser, "DELETE FROM core.events", Cancel);
        var emptied = await client.ReadInspectorAsync(admin, project, beforeEmpty);
        Assert.True(emptied.GetProperty("gap").GetBoolean());
        Assert.Empty(emptied.GetProperty("events").EnumerateArray());

        // covers: AC-6. Every cursor a read returns keeps its session's start, so reading never stretches it.
        clock.Advance(TimeSpan.FromMinutes(5));
        foreach (var later in new[] { fresh, after.GetProperty("cursor").GetString()!, beforeEmpty, emptied.GetProperty("cursor").GetString()! })
        {
            var expired = await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(admin, project, later), Cancel), HttpStatusCode.Gone, "realtime.inspector_expired");
            Assert.Contains("Start it again", expired.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
    }

    // covers: AC-8
    [Fact]
    public async Task One_read_at_a_time_per_account_and_a_bad_cursor_is_refused()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email: "developer@example.com");
        var cursor = await client.OpenInspectorAsync(admin, project);
        var account = AccountId.Parse(admin.Body.GetProperty("account").GetProperty("id").GetString()!, null).Value;

        var gate = host.Services.GetRequiredService<InspectorGate>();
        using (var held = await gate.TryEnterAsync($"account:{account:N}", Cancel))
        {
            Assert.NotNull(held);
            using var busy = await client.SendAsync(ReadRequest(admin, project, cursor), Cancel);
            Assert.Equal("1", busy.Headers.RetryAfter?.ToString());
            await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "realtime.inspector_busy");

            // Another account has its own slot.
            var theirs = await client.OpenInspectorAsync(developer, project);
            await client.ReadInspectorAsync(developer, project, theirs);
        }

        await client.ReadInspectorAsync(admin, project, cursor);

        var tampered = cursor[..^2] + (cursor[^2] == 'A' ? "B" : "A") + cursor[^1];
        foreach (var (session, inProject, text) in new[]
        {
            (admin, project, tampered), (admin, project, "ins_"), (admin, project, "rsm_" + cursor[4..]), (admin, project, new string('x', 200)),
            (admin, other, cursor), (developer, project, cursor),
        })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(session, inProject, text), Cancel), HttpStatusCode.BadRequest, "realtime.inspector_cursor_invalid");
        }
    }

    // covers: AC-5
    [Fact]
    public async Task Filters_changed_between_reads_neither_replay_nor_skip_an_event()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await client.MigrateAsync(admin, project, CreateTable("tasks"), AddColumn("tasks", "title", "text"), SetRules("tasks", read: ["any"], create: ["users"]));
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);
        foreach (var (table, title) in new[] { ("notes", "n1"), ("tasks", "t1"), ("notes", "n2"), ("tasks", "t2") })
        {
            await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, table, key, project, new { title }), HttpStatusCode.Created);
        }

        await host.DeliverAsync();

        var notes = await client.ReadInspectorAsync(admin, project, cursor, "channel=db.default.notes&limit=1");
        Assert.Equal(["n1"], Titles(notes.GetProperty("events")));
        Assert.False(notes.GetProperty("caught_up").GetBoolean());

        // The new filter reads on from after n1: t1 is not skipped, n1 is not shown again.
        var (tasks, next) = await client.ReadAllAsync(admin, project, notes.GetProperty("cursor").GetString()!, "channel=db.default.tasks");
        Assert.Equal(["t1", "t2"], tasks.Select(Title));
        Assert.Empty((await client.ReadAllAsync(admin, project, next)).Events);

        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "n3" }), HttpStatusCode.Created);
        await host.DeliverAsync();
        Assert.Equal(["n3"], (await client.ReadAllAsync(admin, project, next, "types=db.row.created")).Events.Select(Title));

        // A channel filter that drops a whole window answers an empty page that is not caught up, and moves on.
        var window = await client.OpenInspectorAsync(admin, project);
        foreach (var title in new[] { "t3", "t4", "t5", "t6", "t7" })
        {
            await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "tasks", key, project, new { title }), HttpStatusCode.Created);
        }

        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "n4" }), HttpStatusCode.Created);
        await host.DeliverAsync();
        var dropped = await client.ReadInspectorAsync(admin, project, window, "channel=db.default.notes&limit=2");
        Assert.Empty(dropped.GetProperty("events").EnumerateArray());
        Assert.False(dropped.GetProperty("caught_up").GetBoolean());
        Assert.Equal(["n4"], (await client.ReadAllAsync(admin, project, dropped.GetProperty("cursor").GetString()!, "channel=db.default.notes&limit=2")).Events.Select(Title));
    }

    // covers: AC-8
    [Fact]
    public async Task Reads_wait_for_a_process_slot_and_a_slow_log_read_answers_busy()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:MaxConcurrentInspectorReads"] = "1",
            ["Realtime:InspectorReadTimeout"] = "00:00:01",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, project);

        var gate = host.Services.GetRequiredService<InspectorGate>();
        using (var held = await gate.TryEnterAsync("account:someone-else", Cancel))
        {
            Assert.NotNull(held);
            var started = Stopwatch.GetTimestamp();
            using var busy = await client.SendAsync(ReadRequest(admin, project, cursor), Cancel);
            Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(900), "The read waited for a slot.");
            Assert.Equal("1", busy.Headers.RetryAfter?.ToString());
            await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "realtime.inspector_busy");
        }

        // Hold the log so the read cannot finish within its timeout.
        await using (var locker = new NpgsqlConnection(postgres.SuperuserFor(owner)))
        {
            await locker.OpenAsync(Cancel);
            await using var transaction = await locker.BeginTransactionAsync(Cancel);
            await using (var command = new NpgsqlCommand("LOCK TABLE core.events IN ACCESS EXCLUSIVE MODE", locker, transaction))
            {
                await command.ExecuteNonQueryAsync(Cancel);
            }

            using var slow = await client.SendAsync(ReadRequest(admin, project, cursor), Cancel);
            await ApiTestHost.ProblemAsync(slow, HttpStatusCode.ServiceUnavailable, "realtime.inspector_busy");
            await transaction.RollbackAsync(Cancel);
        }

        // Both slots came back.
        await client.ReadInspectorAsync(admin, project, cursor);
    }

    private static string Title(JsonElement inspected) => inspected.GetProperty("data").GetProperty("row").GetProperty("title").GetString()!;

    private static List<string> Titles(JsonElement events) => [.. events.EnumerateArray().Select(Title)];

    private static List<string> Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static string? FieldError(JsonElement problem, string field) =>
        problem.GetProperty("errors").EnumerateArray().FirstOrDefault(e => e.GetProperty("field").GetString() == field) is { ValueKind: JsonValueKind.Object } error
            ? error.GetProperty("code").GetString()
            : null;
}
