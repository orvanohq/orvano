using System.Net;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0042, AC-9 and AC-8: over real sockets with real access tokens, a user never receives another user's rows, a
/// filter or a row channel never widens the rules, a guest sees nothing private, a server key sees everything, and no
/// event crosses projects. An owner move tells the old reader the row left.
/// </summary>
public sealed class RealtimeIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerNotes = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-6, AC-8, AC-9
    [Fact]
    public async Task A_user_never_receives_another_users_rows_whatever_it_subscribes_to()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var (other, otherKey) = await client.NotesProjectAsync(admin, OwnerNotes, "Other");
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead]);
        var (_, otherWatcherKey) = await client.CreateKeyAsync(admin, other, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead]);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var stranger = await client.SignedInUserAsync(otherKey, other, Cancel);
        var first = (await client.InsertAsync(a.AccessToken, project, "notes", new { title = "a's first" })).GetProperty("id").GetString()!;
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        var (guest, _) = await host.SignedInAsync(project, null);
        var (watcher, _) = await host.SignedInAsync(project, watcherKey);
        var (elsewhere, _) = await host.SignedInAsync(other, otherWatcherKey);
        var (strangerSocket, _) = await host.SignedInAsync(other, stranger.AccessToken);
        await using (asA)
        await using (asB)
        await using (guest)
        await using (watcher)
        await using (elsewhere)
        await using (strangerSocket)
        {
            await asA.SubscribeAsync("mine", "db.default.notes");
            await asB.SubscribeAsync("all", "db.default.notes");
            await asB.SubscribeAsync("by-owner", "db.default.notes", new Dictionary<string, object> { ["owner_id"] = a.UserId });
            await asB.SubscribeAsync("by-id", "db.default.notes", new Dictionary<string, object> { ["id"] = first });
            await asB.SubscribeAsync("row", $"db.default.notes.{first}");
            // Spec 0101, AC-10: rules that can never match a guest answer it like a table that does not exist.
            await guest.SendAsync(new { type = "subscribe", id = "all", channel = "db.default.notes" });
            await guest.ExpectErrorAsync("realtime.channel_not_found");
            await watcher.SubscribeAsync("all", "db.default.notes");
            await elsewhere.SubscribeAsync("all", "db.default.notes");
            await strangerSocket.SubscribeAsync("all", "db.default.notes");

            await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"notes/{first}", a.AccessToken, project, new { title = "a's first, edited" }));
            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "a's second" });
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"notes/{first}", a.AccessToken, project), Cancel)).StatusCode);
            await client.InsertAsync(stranger.AccessToken, other, "notes", new { title = "the stranger's" });
            await host.DeliverAsync();

            string[] expected = ["db.row.updated", "db.row.created", "db.row.deleted"];
            Assert.Equal(expected, await TypesAsync(asA, 3));
            Assert.Equal(expected, await TypesAsync(watcher, 3));
            await asA.ExpectNothingAsync();
            await asB.ExpectNothingAsync();
            await guest.ExpectNothingAsync();
            await watcher.ExpectNothingAsync();

            // The other project's key and user see only the other project's row.
            var (_, otherEvent) = await elsewhere.ExpectEventAsync();
            Assert.Equal("the stranger's", otherEvent.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            var (_, strangerEvent) = await strangerSocket.ExpectEventAsync();
            Assert.Equal("the stranger's", strangerEvent.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
            await elsewhere.ExpectNothingAsync();
            await strangerSocket.ExpectNothingAsync();
        }
    }

    // covers: AC-7, AC-9
    [Fact]
    public async Task A_deleted_row_is_sent_as_its_id_and_an_owner_move_tells_the_old_reader_it_left()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var c = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        var (asC, _) = await host.SignedInAsync(project, c.AccessToken);
        await using (asA)
        await using (asB)
        await using (asC)
        {
            await asA.SubscribeAsync("mine", "db.default.notes", new Dictionary<string, object> { ["title"] = "never matches" });
            await asB.SubscribeAsync("mine", "db.default.notes");
            await asC.SubscribeAsync("mine", "db.default.notes");

            var id = (await client.InsertAsync(a.AccessToken, project, "notes", new { title = "moving" })).GetProperty("id").GetString()!;
            await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"notes/{id}", key, project, new { owner_id = b.UserId }));
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"notes/{id}", key, project), Cancel)).StatusCode);
            await host.DeliverAsync();

            // A's filter never matched its own row, but a row leaving is sent whatever the filter.
            var (ids, left) = await asA.ExpectEventAsync();
            Assert.Equal(["mine"], ids);
            Assert.Equal("db.row.left", left.GetProperty("type").GetString());
            Assert.Equal("db.default.notes.left", left.GetProperty("topic").GetString());
            Assert.Equal(ShortBody(project, id), left.GetProperty("data").GetRawText());
            await asA.ExpectNothingAsync();

            var (_, updated) = await asB.ExpectEventAsync();
            Assert.Equal("db.row.updated", updated.GetProperty("type").GetString());
            Assert.Equal(["owner_id"], updated.GetProperty("data").GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
            Assert.False(updated.GetProperty("data").TryGetProperty("old_owner_id", out _));
            Assert.False(updated.TryGetProperty("actor", out _));
            var (_, deleted) = await asB.ExpectEventAsync();
            Assert.Equal("db.row.deleted", deleted.GetProperty("type").GetString());
            Assert.Equal(ShortBody(project, id), deleted.GetProperty("data").GetRawText());
            await asB.ExpectNothingAsync();

            // C could read neither owner, so it hears of no move.
            await asC.ExpectNothingAsync();
        }
    }

    // covers: AC-7
    [Fact]
    public async Task An_event_over_the_size_cap_is_sent_short_and_marked_truncated()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Realtime:MaxEventBytes"] = "4096" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (guest, _) = await host.SignedInAsync(project, null);
        await using (guest)
        {
            await guest.SubscribeAsync("all", "db.default.notes");
            var id = (await client.InsertAsync(a.AccessToken, project, "notes", new { title = new string('x', 5000) })).GetProperty("id").GetString()!;
            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "short" });
            await host.DeliverAsync();

            var (_, big) = await guest.ExpectEventAsync();
            Assert.True(big.GetProperty("truncated").GetBoolean());
            Assert.Equal(ShortBody(project, id), big.GetProperty("data").GetRawText());
            var (_, small) = await guest.ExpectEventAsync();
            Assert.False(small.TryGetProperty("truncated", out _));
            Assert.Equal("short", small.GetProperty("data").GetProperty("row").GetProperty("title").GetString());
        }
    }

    private static async Task<string[]> TypesAsync(RealtimeClient socket, int count)
    {
        var types = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var (_, message) = await socket.ExpectEventAsync();
            types.Add(message.GetProperty("type").GetString()!);
        }

        return [.. types];
    }

    // A short row body (spec 0094, AC-17): the table, its database and the database's ID, then the row's ID alone.
    private static string ShortBody(string project, string id) =>
        $"{{\"table\":\"notes\",\"database\":\"default\",\"database_id\":\"{DatabaseId.DefaultOf(ProjectId.Parse(project, null))}\",\"row\":{{\"id\":\"{id}\"}}}}";
}
