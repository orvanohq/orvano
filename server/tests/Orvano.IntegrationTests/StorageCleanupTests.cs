using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0041, AC-5, AC-15, AC-18 and AC-19: deleting buckets and projects, the sweep, and the startup check of the storage folder.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageCleanupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deleting_a_bucket_deletes_its_files_in_one_event_and_its_bytes_when_the_job_runs()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "docs" });
        var a = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();
        await client.UploadAsync(key, project, Png, name: "b");
        await client.UploadAsync(key, project, Png, bucket: "docs");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Console(HttpMethod.Delete, "/photos", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{a}/content", key, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        Assert.Equal(3, host.Blobs().Count);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(host.Blobs());

        var deleted = Assert.Single(await StoragePayloadsAsync(owner, project, "bucket.deleted"));
        Assert.Equal(2, deleted.GetProperty("file_count").GetInt64());
        Assert.DoesNotContain("storage.file.deleted photos", await StorageOutboxAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.files f JOIN storage.buckets b ON b.id = f.bucket_id WHERE b.name = 'photos'", Cancel));
    }

    [Fact]
    public async Task Deleting_a_project_forgets_its_rows_and_folder_and_keeps_the_others()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        var (gone, goneKey) = await client.StorageProjectAsync(admin, name: "Gone");
        var (kept, keptKey) = await client.StorageProjectAsync(admin, name: "Kept");
        await client.UploadAsync(goneKey, gone, Png);
        await client.UploadAsync(keptKey, kept, Png);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.False(Directory.Exists(Path.Combine(host.StorageRoot, "projects", gone)));
        Assert.DoesNotContain(host.Blobs(), b => b.StartsWith($"projects/{gone}/", StringComparison.Ordinal));
        Assert.Single(host.Blobs(), b => b.StartsWith(Path.Combine("projects", kept), StringComparison.Ordinal));
        foreach (var table in new[] { "storage.buckets", "storage.files" })
        {
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, gone));
            Assert.Equal(1L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, kept));
        }
    }

    [Fact]
    public async Task Forgetting_a_project_deletes_its_files_in_batches_and_goes_on_after_a_stop()
    {
        const int Files = ForgetProjectJob.BatchSize + 500;
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.UploadAsync(key, project, Png);
        var id = ProjectId.Parse(project, null);
        await ExecuteAsync(owner, """
            INSERT INTO storage.files (id, project_id, bucket_id, name, size, mime_type, sha256, blob_id, created_at, updated_at)
            SELECT gen_random_uuid(), b.project_id, b.id, 'f' || n, 1, 'application/octet-stream', sha256('x'), gen_random_uuid(), now(), now()
            FROM storage.buckets b, generate_series(2, $2) AS n
            WHERE b.project_id = $1
            """, Cancel, id.Value, Files);

        // The second delete statement on the files fails once; a sequence counts on through the rollback.
        await ExecuteAsync(owner, """
            CREATE SEQUENCE storage.test_deletes;
            CREATE FUNCTION storage.test_stop() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
              IF nextval('storage.test_deletes') = 2 THEN RAISE EXCEPTION 'stopped by the test'; END IF;
              RETURN NULL;
            END $$;
            CREATE TRIGGER test_stop AFTER DELETE ON storage.files FOR EACH STATEMENT EXECUTE FUNCTION storage.test_stop();
            """, Cancel);

        await host.EnqueueJobAsync(StorageJobs.ForgetProject, new StorageProjectRef(id), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(500L, await CountAsync("files"));
        Assert.Equal(1L, await CountAsync("buckets"));
        Assert.Single(host.Blobs());

        await host.EnqueueJobAsync(StorageJobs.ForgetProject, new StorageProjectRef(id), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await CountAsync("files"));
        Assert.Equal(0L, await CountAsync("buckets"));
        Assert.Empty(host.Blobs());

        Task<long> CountAsync(string table) => ScalarAsync<long>(owner, $"SELECT count(*) FROM storage.{table} WHERE project_id = $1", Cancel, id.Value);
    }

    [Fact]
    public async Task The_sweep_removes_old_orphans_stale_staged_writes_and_folders_of_gone_projects_and_keeps_live_bytes()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.UploadAsync(key, project, Png);
        var live = Assert.Single(host.Blobs());
        var bucket = (await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, "/photos", admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("id").GetString()!;

        // Spec 0047: on S3 the orphan and the stray are objects in the bucket, aged by the sweep's clock against the
        // store's LastModified; staged writes stay on disk on both backends.
        var blob = Guid.CreateVersion7().ToString("N");
        var orphan = $"projects/{project}/{bucket}/{blob[^2..]}/{blob}";
        await host.PlantAsync(orphan, [1]);
        var stray = $"projects/{ProjectId.New()}/x";
        await host.PlantAsync(stray, [1]);
        var staged = Path.Combine(host.StorageRoot, "tmp", Guid.NewGuid().ToString("N") + ".part");
        await File.WriteAllBytesAsync(staged, [1], Cancel);

        // Young orphans and staged writes stay: an upload may be about to commit them.
        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(host.Holds(orphan));
        Assert.True(File.Exists(staged));
        Assert.False(host.Holds(stray));

        clock.Advance(TimeSpan.FromDays(2));
        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(host.Holds(orphan));
        Assert.False(File.Exists(staged));
        Assert.Equal([live], host.Blobs());
    }

    [Fact]
    public async Task A_relative_root_path_fails_validation_naming_the_setting()
    {
        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Storage:RootPath"] = "relative/storage" });

        var failure = factory.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains("Storage:RootPath", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_root_path_that_cannot_be_written_stops_startup_naming_it()
    {
        var blocker = Path.Combine(Path.GetTempPath(), "orvano-storage-blocker-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(blocker, "a file, not a folder", Cancel);
        try
        {
            var root = Path.Combine(blocker, "storage");
            await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Storage:RootPath"] = root });
            AuditCoverage.Skip(factory, "the host never starts");

            var thrown = await Record.ExceptionAsync(() => factory.StartAsync(Cancel));

            Assert.NotNull(thrown);
            Assert.Contains("Storage:RootPath", thrown + factory.Logs.AllText, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(blocker);
        }
    }
}
