using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0042, AC-14: the <c>storage.{bucket}</c> channel over real sockets. File events reach a key subscribed to their
/// bucket only, without the old owner and with the short deleted form; a caller under rules gets
/// <c>realtime.channel_not_found</c> for public and private buckets alike (spec 0041 leaves every bucket's rules empty);
/// <c>bucket.deleted</c> ends the bucket's subscriptions.
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class RealtimeStorageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] WatchScopes = [ApiScopes.RealtimeRead, ApiScopes.StorageRead];

    // covers: AC-14
    [Fact]
    public async Task A_key_receives_its_buckets_file_events_without_the_old_owner_and_the_short_deleted_form()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "avatars" });
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, WatchScopes);
        var (_, noStorageKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead]);
        var owner = await client.CreateUserIdAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (watcher, _) = await host.SignedInAsync(project, watcherKey);
        var (blind, _) = await host.SignedInAsync(project, noStorageKey);
        await using (watcher)
        await using (blind)
        {
            await watcher.SubscribeAsync("photos", "storage.photos");
            await blind.SendAsync(new { type = "subscribe", id = "photos", channel = "storage.photos" });
            await blind.ExpectErrorAsync("realtime.channel_forbidden");

            var file = await client.UploadAsync(key, project, Png, name: "pets/cat.png", ownerId: owner);
            var id = file.GetProperty("id").GetString()!;
            await client.UploadAsync(key, project, Png, bucket: "avatars");
            await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"photos/files/{id}", key, project, new { owner_id = (string?)null }), Cancel),
                HttpStatusCode.OK, Cancel);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"photos/files/{id}", key, project), Cancel)).StatusCode);
            await host.DeliverAsync();

            var (subscriptions, created) = await watcher.ExpectEventAsync();
            Assert.Equal(["photos"], subscriptions);
            Assert.Equal("storage.file.created", created.GetProperty("type").GetString());
            Assert.Equal("storage.photos.created", created.GetProperty("topic").GetString());
            var createdFile = created.GetProperty("data").GetProperty("file");
            Assert.Equal(id, createdFile.GetProperty("id").GetString());
            Assert.Equal("pets/cat.png", createdFile.GetProperty("name").GetString());
            Assert.Equal(owner, createdFile.GetProperty("owner_id").GetString());
            Assert.Equal(["file"], Keys(created.GetProperty("data")));

            var (_, updated) = await watcher.ExpectEventAsync();
            Assert.Equal("storage.file.updated", updated.GetProperty("type").GetString());
            Assert.Equal(["content_replaced", "file"], Keys(updated.GetProperty("data")));
            Assert.False(updated.GetProperty("data").GetProperty("content_replaced").GetBoolean());
            Assert.Equal(JsonValueKind.Null, updated.GetProperty("data").GetProperty("file").GetProperty("owner_id").ValueKind);

            var (_, deleted) = await watcher.ExpectEventAsync();
            Assert.Equal("storage.file.deleted", deleted.GetProperty("type").GetString());
            var data = deleted.GetProperty("data");
            Assert.Equal(["bucket", "bucket_id", "file_id"], Keys(data));
            Assert.Equal(id, data.GetProperty("file_id").GetString());
            Assert.Equal("photos", data.GetProperty("bucket").GetString());
            Assert.Equal(file.GetProperty("bucket_id").GetString(), data.GetProperty("bucket_id").GetString());

            // The avatars upload went to nobody: no one subscribed to that bucket.
            await watcher.ExpectNothingAsync();
            await blind.ExpectNothingAsync();
        }
    }

    // covers: AC-14
    [Fact]
    public async Task A_user_and_a_guest_get_channel_not_found_for_public_and_private_buckets_alike()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "docs", @public = true });
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, WatchScopes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        var (guest, _) = await host.SignedInAsync(project, null);
        var (watcher, _) = await host.SignedInAsync(project, watcherKey);
        await using (asUser)
        await using (guest)
        await using (watcher)
        {
            foreach (var socket in new[] { asUser, guest })
            {
                foreach (var bucket in new[] { "photos", "docs", "missing" })
                {
                    await socket.SendAsync(new { type = "subscribe", id = bucket, channel = $"storage.{bucket}" });
                    var error = await socket.ExpectErrorAsync("realtime.channel_not_found");
                    Assert.Equal(bucket, error.GetProperty("id").GetString());
                }
            }

            // A key sees both buckets, and a missing one answers the same way.
            await watcher.SubscribeAsync("docs", "storage.docs");
            await watcher.SendAsync(new { type = "subscribe", id = "missing", channel = "storage.missing" });
            await watcher.ExpectErrorAsync("realtime.channel_not_found");

            await client.UploadAsync(key, project, Png, bucket: "docs", ownerId: user.UserId);
            await host.DeliverAsync();
            var (_, created) = await watcher.ExpectEventAsync();
            Assert.Equal("storage.file.created", created.GetProperty("type").GetString());
            await asUser.ExpectNothingAsync();
            await guest.ExpectNothingAsync();
        }
    }

    // covers: AC-14
    [Fact]
    public async Task Deleting_a_bucket_ends_its_subscriptions_and_an_update_keeps_them()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "avatars" });
        var (_, watcherKey) = await client.CreateKeyAsync(admin, project, Cancel, WatchScopes);
        await client.UploadAsync(key, project, Png);
        await host.StartRealtimeAsync();

        var (watcher, _) = await host.SignedInAsync(project, watcherKey);
        await using (watcher)
        {
            await watcher.SubscribeAsync("photos", "storage.photos");
            await watcher.SubscribeAsync("avatars", "storage.avatars");

            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/storage/buckets/avatars", admin, project, new { max_file_size = 1024 * 1024 }), Cancel),
                HttpStatusCode.OK, Cancel);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/photos", admin, project), Cancel)).StatusCode);
            await host.DeliverAsync();

            var gone = await watcher.ExpectAsync("unsubscribed");
            Assert.Equal(("photos", "realtime.channel_gone"), (gone.GetProperty("id").GetString(), gone.GetProperty("reason").GetString()));
            await watcher.ExpectNothingAsync();

            // The updated bucket still delivers; a bucket made again under the old name needs a new subscribe.
            await client.CreateBucketAsync(admin, project, new { name = "photos" });
            await client.UploadAsync(key, project, Png, bucket: "avatars");
            await client.UploadAsync(key, project, Png);
            await host.DeliverAsync();
            var (subscriptions, created) = await watcher.ExpectEventAsync();
            Assert.Equal(["avatars"], subscriptions);
            Assert.Equal("storage.avatars.created", created.GetProperty("topic").GetString());
            await watcher.ExpectNothingAsync();
        }
    }

    private static string[] Keys(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];
}
