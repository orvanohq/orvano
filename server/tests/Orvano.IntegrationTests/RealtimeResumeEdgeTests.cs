using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0046, the edges: file events replay like row events, a bucket change in the gap forces a fetch, a log trimmed
/// past the cursor or a gap longer than the scan bound is expired, and a replay slot is free again after each resume.
/// </summary>
public sealed class RealtimeResumeEdgeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] WatchScopes = [ApiScopes.RealtimeRead, ApiScopes.StorageRead];

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-4, AC-7
    [Fact]
    public async Task A_file_event_replays_and_a_bucket_change_in_the_gap_forces_a_fetch()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, WatchScopes);
        await host.StartRealtimeAsync();

        var (dropped, ready) = await host.SignedInAsync(project, watcherKey);
        await dropped.DisposeAsync();
        var file = await client.UploadAsync(key, project, Png, name: "pets/cat.png");
        await host.DeliverAsync();

        var (back, _) = await host.SignedInAsync(project, watcherKey);
        string cursor;
        await using (back)
        {
            await back.ResumeAsync(ready.Cursor(), ("photos", "storage.photos"));
            var (subscriptions, message) = await back.ExpectEventAsync();
            Assert.Equal(["photos"], subscriptions);
            Assert.Equal(("storage.file.created", file.GetProperty("id").GetString()),
                (message.GetProperty("type").GetString(), message.GetProperty("data").GetProperty("file").GetProperty("id").GetString()));
            cursor = await back.ExpectResumedAsync(null, 1);
        }

        // The bucket changes while the client is away: the replay would cross it.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/storage/buckets/photos", admin, project, new { max_file_size = 1024 * 1024 }), Cancel),
            HttpStatusCode.OK, Cancel);
        await client.UploadAsync(key, project, Png, name: "pets/dog.png");
        await host.DeliverAsync();
        var (again, _) = await host.SignedInAsync(project, watcherKey);
        await using (again)
        {
            await again.ResumeAsync(cursor, ("photos", "storage.photos"));
            await again.ExpectResumedAsync("realtime.resume_changed");
            await again.ExpectNothingAsync();
        }
    }

    // covers: AC-8
    [Fact]
    public async Task A_trimmed_log_or_a_gap_past_the_scan_bound_is_expired_and_a_slot_frees_after_each_resume()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Realtime:ResumeMaxScan"] = "1000",
            ["Realtime:MaxConcurrentResumes"] = "1",
            ["Realtime:ResumeQueueTimeout"] = "00:00:02",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        await host.StartRealtimeAsync();

        // One slot, used three times in a row: each resume gives it back.
        for (var i = 0; i < 3; i++)
        {
            var (socket, ready) = await host.SignedInAsync(project, null);
            await using (socket)
            {
                await socket.ResumeAsync(ready.Cursor(), ("notes", "db.default.notes"));
                await socket.ExpectResumedAsync(null);
            }
        }

        // More than ResumeMaxScan log positions behind the head.
        var (far, farReady) = await host.SignedInAsync(project, null);
        await far.DisposeAsync();
        foreach (var count in (int[])[600, 401])
        {
            var rows = Enumerable.Range(0, count).Select(i => new { title = $"bulk {i}" }).ToArray();
            await JsonAsync(await client.SendAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes/bulk", key, project, new { rows }), Cancel), HttpStatusCode.Created, Cancel);
        }

        await host.DeliverAsync();
        var (behind, _) = await host.SignedInAsync(project, null);
        await using (behind)
        {
            await behind.ResumeAsync(farReady.Cursor(), ("notes", "db.default.notes"));
            await behind.ExpectResumedAsync("realtime.resume_expired");
        }

        // The log trimmed past the cursor's place.
        var head = await host.HeadAsync();
        var cursor = host.GuestCursor(project, head, DateTimeOffset.UtcNow);
        await client.InsertAsync(key, project, "notes", new { title = "first after" });
        await client.InsertAsync(key, project, "notes", new { title = "second after" });
        await host.DeliverAsync();
        await TenancyTestHelpers.ColumnAsync(owner, "DELETE FROM core.events WHERE position <= $1 RETURNING position::text", Cancel, head + 1);
        var (trimmed, _) = await host.SignedInAsync(project, null);
        await using (trimmed)
        {
            await trimmed.ResumeAsync(cursor, ("notes", "db.default.notes"));
            await trimmed.ExpectResumedAsync("realtime.resume_expired");
        }
    }
}
