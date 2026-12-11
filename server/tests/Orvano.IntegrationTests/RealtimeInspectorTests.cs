using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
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
        Assert.Equal("db.notes.created", row.GetProperty("topic").GetString());
        Assert.Equal(["db.notes", $"db.notes.{id}"], Strings(row.GetProperty("channels")));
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

    private static List<string> Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];
}
