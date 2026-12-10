using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Uploads;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UploadTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0045, AC-10, AC-13 and AC-18: expiry, the trim, the sweep of orphan partials, and bucket and project deletes.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ResumableUploadExpiryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(OrvanoAppFactory Host, HttpClient Client, string Owner, TestSession Admin, string Project, string Key, ManualClock Clock)> StartAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        return (host, client, owner, admin, project, key, clock);
    }

    private static async Task TrimAsync(OrvanoAppFactory host)
    {
        await host.EnqueueJobAsync(UploadTrimJob.Definition, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    [Fact]
    public async Task An_abandoned_upload_expires_at_once_and_the_trim_removes_its_row_and_bytes()
    {
        var (host, client, owner, _, project, key, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (abandoned, _) = await client.CreateUploadAsync(key, project, 1000);
        using (await client.SendAllAsync(abandoned, key, project, Bytes(400), 400))
        {
        }

        var (active, _) = await client.CreateUploadAsync(key, project, 1000);
        Assert.Single(host.Partials());

        // An append moves the expiry; an idle upload keeps its old one.
        clock.Advance(TimeSpan.FromHours(20));
        using (var moved = await client.SendAsync(Append(active, key, project, 0, Bytes(100)), Cancel))
        {
            var expires = DateTimeOffset.Parse(HeaderOf(moved, "Upload-Expires")!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(expires > clock.GetUtcNow() + TimeSpan.FromHours(23), expires.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }

        clock.Advance(TimeSpan.FromHours(5));
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, abandoned, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        await ProblemAsync(await client.SendAsync(Append(abandoned, key, project, 400, Bytes(10)), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        Assert.Equal(2, host.Partials().Count);

        await TrimAsync(host);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
        Assert.Single(host.Partials());
        Assert.Equal(100, await client.OffsetAsync(active, key, project));
    }

    [Fact]
    public async Task No_upload_lives_past_its_max_lifetime_and_a_finished_one_is_forgotten_after_the_idle_lifetime()
    {
        var (host, client, owner, _, project, key, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (busy, _) = await client.CreateUploadAsync(key, project, 10_000);
        var (done, _) = await client.CreateUploadAsync(key, project, 10);
        using (await client.SendAllAsync(done, key, project, Bytes(10), 10))
        {
        }

        // Appends every 20 hours keep it alive until the max lifetime (7 days after its create), not past it.
        for (var day = 0; day < 8; day++)
        {
            clock.Advance(TimeSpan.FromHours(20));
            using var appended = await client.SendAsync(Append(busy, key, project, day * 10, Bytes(10)), Cancel);
            Assert.Equal(HttpStatusCode.NoContent, appended.StatusCode);
        }

        Assert.Equal(80, await client.OffsetAsync(busy, key, project));
        clock.Advance(TimeSpan.FromHours(10));
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, busy, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, done, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        await TrimAsync(host);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
        Assert.Empty(host.Partials());

        // The finished upload's file is untouched.
        Assert.Single(host.Files());
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
    }

    [Fact]
    public async Task The_trim_leaves_an_upload_whose_lease_is_live()
    {
        var (host, client, owner, _, project, key, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (location, _) = await client.CreateUploadAsync(key, project, 1000);
        clock.Advance(TimeSpan.FromDays(2));
        await ExecuteAsync(owner, "UPDATE storage.uploads SET lease_id = gen_random_uuid(), lease_until = $1", Cancel, clock.GetUtcNow().AddSeconds(30));

        await TrimAsync(host);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));

        clock.Advance(TimeSpan.FromMinutes(1));
        await TrimAsync(host);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
        _ = location;
    }

    [Fact]
    public async Task The_sweep_removes_a_day_old_partial_that_no_row_names()
    {
        var (host, client, owner, _, project, key, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (location, _) = await client.CreateUploadAsync(key, project, 1000);
        using (await client.SendAllAsync(location, key, project, Bytes(10), 10))
        {
        }

        var kept = Assert.Single(host.Partials());
        var orphan = Path.Combine(host.StorageRoot, Path.GetDirectoryName(kept)!, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(orphan, [1, 2, 3], Cancel);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow);

        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(File.Exists(orphan));

        // A day later (and with the live upload's bytes on disk as old), only the orphan goes.
        clock.Advance(TimeSpan.FromDays(2));
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(Path.Combine(host.StorageRoot, kept), DateTime.UtcNow.AddDays(-3));
        await ExecuteAsync(owner, "UPDATE storage.uploads SET expires_at = $1", Cancel, clock.GetUtcNow().AddDays(1));
        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(File.Exists(orphan));
        Assert.Equal([kept], host.Partials());
    }

    [Fact]
    public async Task Deleting_the_bucket_or_the_project_removes_uploads_and_their_bytes()
    {
        var (host, client, owner, admin, project, key, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        await client.CreateBucketAsync(admin, project, new { name = "docs" });
        var (inPhotos, _) = await client.CreateUploadAsync(key, project, 100);
        using (await client.SendAllAsync(inPhotos, key, project, Bytes(10), 10))
        {
        }

        var (inDocs, _) = await client.CreateUploadAsync(key, project, 100, bucket: "docs");
        using (await client.SendAllAsync(inDocs, key, project, Bytes(10), 10))
        {
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Console(HttpMethod.Delete, "/photos", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, inPhotos, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(host.Partials());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
        Assert.Empty(host.Partials());
    }
}
