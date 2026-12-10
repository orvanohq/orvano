using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0043, AC-16: the realtime <c>storage.{bucket}</c> channel agrees with the REST read rule. An owner only bucket
/// sends each file's events to its owner alone, an owner move sends <c>storage.file.left</c> to the old owner and
/// <c>storage.file.updated</c> to the new one, and a rules change counts from the next event.
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class RealtimeStoragePermissionsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string[] L(params string[] items) => items;

    [Fact]
    public async Task Owners_get_their_files_events_and_an_owner_move_sends_left_and_updated()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "private", rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        var (guest, _) = await host.SignedInAsync(project, null);
        await using (asA)
        await using (asB)
        await using (guest)
        {
            await asA.SubscribeAsync("p", "storage.private");
            await asB.SubscribeAsync("p", "storage.private");
            await guest.SendAsync(new { type = "subscribe", id = "p", channel = "storage.private" });
            await guest.ExpectErrorAsync("realtime.channel_not_found");

            var id = (await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "private", "a.png")).GetProperty("id").GetString()!;
            await host.DeliverAsync();
            var (_, created) = await asA.ExpectEventAsync();
            Assert.Equal("storage.file.created", created.GetProperty("type").GetString());
            await asB.ExpectNothingAsync();

            // The key moves the file to B: A loses it, B gains it.
            await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"private/files/{id}", key, project, new { owner_id = b.UserId }), Cancel), HttpStatusCode.OK, Cancel);
            await host.DeliverAsync();
            var (_, left) = await asA.ExpectEventAsync();
            Assert.Equal("storage.file.left", left.GetProperty("type").GetString());
            Assert.Equal("storage.private.left", left.GetProperty("topic").GetString());
            Assert.Equal(id, left.GetProperty("data").GetProperty("file_id").GetString());
            var (_, gained) = await asB.ExpectEventAsync();
            Assert.Equal("storage.file.updated", gained.GetProperty("type").GetString());
            Assert.Equal(b.UserId, gained.GetProperty("data").GetProperty("file").GetProperty("owner_id").GetString());

            // What each socket sees now matches what REST answers each user.
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}", a.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
            await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}", b.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);

            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"private/files/{id}", b.AccessToken, project), Cancel)).StatusCode);
            await host.DeliverAsync();
            var (_, deleted) = await asB.ExpectEventAsync();
            Assert.Equal("storage.file.deleted", deleted.GetProperty("type").GetString());
            await asA.ExpectNothingAsync();
        }
    }

    [Fact]
    public async Task Opening_a_bucket_to_users_counts_from_the_next_event_and_closing_it_ends_the_subscription()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "shared", rules = new { read = L("owner"), create = L("users") } });
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asB)
        {
            await asB.SubscribeAsync("s", "storage.shared");
            await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "shared", "first.png");
            await host.DeliverAsync();
            await asB.ExpectNothingAsync();

            await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/shared", admin, project, new { rules = new { read = L("users") } }), Cancel), HttpStatusCode.OK, Cancel);
            var second = (await StoragePermissionsTests.UploadAsUserAsync(client, a.AccessToken, project, "shared", "second.png")).GetProperty("id").GetString()!;
            await host.DeliverAsync();
            var (_, created) = await asB.ExpectEventAsync();
            Assert.Equal(second, created.GetProperty("data").GetProperty("file").GetProperty("id").GetString());
            await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"shared/files/{second}", b.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);

            // Closing the bucket to users ends B's subscription at the change's place in the log.
            await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/shared", admin, project, new { rules = new { read = L(), create = L() } }), Cancel), HttpStatusCode.OK, Cancel);
            await host.DeliverAsync();
            var gone = await asB.ExpectAsync("unsubscribed");
            Assert.Equal(("s", "realtime.channel_gone"), (gone.GetProperty("id").GetString(), gone.GetProperty("reason").GetString()));
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "shared/files", b.AccessToken, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        }
    }
}
