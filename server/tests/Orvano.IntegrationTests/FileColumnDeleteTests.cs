using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FileColumnTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0051: deleting a row deletes its files under the bucket's rules (AC-9, AC-10, AC-12).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class FileColumnDeleteTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string JobCount = "SELECT count(*) FROM core.jobs WHERE kind = 'storage.delete_row_files'";

    private static Task<long> FileCountAsync(string owner, string project) =>
        ScalarAsync<long>(owner, "SELECT count(*) FROM storage.files WHERE core.typeid('prj', project_id) = $1", Cancel, project);

    private static async Task<bool> FileExistsAsync(HttpClient client, string key, string project, string bucket, string id) =>
        (await client.SendAsync(Files(HttpMethod.Get, $"{bucket}/files/{id}", key, project), Cancel)).StatusCode == HttpStatusCode.OK;

    [Fact]
    public async Task Deleting_a_row_deletes_the_files_of_its_delete_columns_once_the_job_runs()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var cover = await client.UploadIdAsync(a.AccessToken, project, "public");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo, cover })).GetProperty("id").GetString()!;
        Assert.Equal(2, host.Blobs().Count);

        // A dry run queues nothing.
        var dry = Rows(HttpMethod.Delete, $"posts/{post}", a.AccessToken, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        Assert.True((await client.SendAsync(dry, Cancel)).IsSuccessStatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, JobCount, Cancel));

        // The delete itself answers at once and queues one job; the file goes when it runs.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{post}", a.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, JobCount, Cancel));
        Assert.True(await FileExistsAsync(client, key, project, "private", photo));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        // photo (delete) is gone with its bytes and one system event; cover (keep) stays.
        Assert.False(await FileExistsAsync(client, key, project, "private", photo));
        Assert.True(await FileExistsAsync(client, key, project, "public", cover));
        Assert.Single(host.Blobs());
        var deleted = Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.deleted"));
        Assert.Equal(photo, deleted.GetProperty("file").GetProperty("id").GetString());
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT actor_type FROM core.outbox_events WHERE project_id = $1 AND type = 'storage.file.deleted'", Cancel,
            Wire.Ids.ProjectId.Parse(project, null).Value));

        // A second run of the same work (a retry) finds nothing to do.
        await ExecuteAsync(owner, "UPDATE core.jobs SET state = 'queued', attempts = 0 WHERE kind = 'storage.delete_row_files'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.deleted"));
    }

    [Fact]
    public async Task The_job_deletes_only_what_the_deleting_caller_may_delete_now()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project,
            CreateTable("shared"),
            FileColumn("shared", "photo", "private", "delete"),
            SetRules("shared", read: ["users"], create: ["users"], update: ["users"], delete: ["users"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, "dev@orvano.example.com");

        // B deletes A's row: B may delete the row but not A's private file, so the file stays.
        var aPhoto = await client.UploadIdAsync(a.AccessToken, project, "private");
        var row = (await client.InsertAsync(a.AccessToken, project, "shared", new { photo = aPhoto })).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"shared/{row}", b.AccessToken, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(await FileExistsAsync(client, key, project, "private", aPhoto));

        // A server key and a member bypass the rules, so their deletes take the file.
        var byKey = (await client.InsertAsync(a.AccessToken, project, "shared", new { photo = aPhoto })).GetProperty("id").GetString()!;
        var bPhoto = await client.UploadIdAsync(b.AccessToken, project, "private");
        var byMember = (await client.InsertAsync(b.AccessToken, project, "shared", new { photo = bPhoto })).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"shared/{byKey}", key, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/tables/shared/rows/{byMember}", developer, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(await FileExistsAsync(client, key, project, "private", aPhoto));
        Assert.False(await FileExistsAsync(client, key, project, "private", bPhoto));

        // The bucket's rules are read when the job runs: closing delete before it runs keeps the file.
        var cPhoto = await client.UploadIdAsync(a.AccessToken, project, "private");
        var late = (await client.InsertAsync(a.AccessToken, project, "shared", new { photo = cPhoto })).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"shared/{late}", a.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(StorageTestSupport.Console(HttpMethod.Patch, "/private", admin, project,
            new { rules = new { delete = Array.Empty<string>() } }), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(await FileExistsAsync(client, key, project, "private", cPhoto));
        Assert.Equal(1L, await FileCountAsync(owner, project));
    }

    [Fact]
    public async Task A_failure_halfway_rolls_the_whole_job_back_and_a_retry_finishes_it()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project,
            CreateTable("albums"),
            FileColumn("albums", "front", "private", "delete"),
            FileColumn("albums", "back", "private", "delete"));
        var front = await client.UploadIdAsync(key, project, "private");
        var back = await client.UploadIdAsync(key, project, "private");
        var album = (await client.InsertAsync(key, project, "albums", new { front, back })).GetProperty("id").GetString()!;

        // A test only trigger fails the delete of the file with the higher ID, so the first delete has already run.
        var last = new[] { front, back }.Select(id => Wire.Ids.FileId.Parse(id, null).Value).Max();
        await ExecuteAsync(owner, $"""
            CREATE FUNCTION storage.test_fail_delete() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF OLD.id = '{last}' THEN RAISE EXCEPTION 'planted failure'; END IF; RETURN OLD; END $$;
            CREATE TRIGGER test_fail_delete BEFORE DELETE ON storage.files FOR EACH ROW EXECUTE FUNCTION storage.test_fail_delete();
            """, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"albums/{album}", key, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        // Nothing was deleted: both files, both blobs, no event, no blob job.
        Assert.True(await FileExistsAsync(client, key, project, "private", front));
        Assert.True(await FileExistsAsync(client, key, project, "private", back));
        Assert.Equal(2, host.Blobs().Count);
        Assert.Empty(await StoragePayloadsAsync(owner, project, "storage.file.deleted"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'storage.delete_blobs'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, JobCount + " AND attempts = 1 AND state = 'queued'", Cancel));

        // With the fault gone the retry deletes both.
        await ExecuteAsync(owner, "DROP TRIGGER test_fail_delete ON storage.files; DROP FUNCTION storage.test_fail_delete();", Cancel);
        clock.Advance(TimeSpan.FromHours(1));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(await FileExistsAsync(client, key, project, "private", front));
        Assert.False(await FileExistsAsync(client, key, project, "private", back));
        Assert.Empty(host.Blobs());
        Assert.Equal(2, (await StoragePayloadsAsync(owner, project, "storage.file.deleted")).Count);
    }

    [Fact]
    public async Task A_rolled_back_transaction_queues_nothing_and_a_committed_one_queues_its_deletes()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var photo = await client.UploadIdAsync(key, project, "private");
        var post = (await client.InsertAsync(key, project, "posts", new { photo })).GetProperty("id").GetString()!;

        // The delete step runs, then a later step fails: the whole transaction rolls back with its queued job.
        var failing = WithKey(HttpMethod.Post, "/v1/db/default/transactions", key, project, new
        {
            steps = new object[]
            {
                new { op = "delete", table = "posts", row_id = post },
                new { op = "update", table = "posts", row_id = post, data = new { title = "gone" } },
            },
        });
        Assert.False((await client.SendAsync(failing, Cancel)).IsSuccessStatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, JobCount, Cancel));

        var ok = WithKey(HttpMethod.Post, "/v1/db/default/transactions", key, project, new { steps = new object[] { new { op = "delete", table = "posts", row_id = post } } });
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ok, Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, JobCount, Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(await FileExistsAsync(client, key, project, "private", photo));
    }

    [Fact]
    public async Task A_users_delete_keeps_another_users_file_a_refused_delete_queues_nothing_and_a_shared_file_goes_once()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project,
            CreateTable("albums"),
            FileColumn("albums", "front", "private", "delete"),
            FileColumn("albums", "back", "private", "delete"));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);

        // A post of A holding B's file (written by a key): A's delete keeps B's file.
        var bPhoto = await client.UploadIdAsync(b.AccessToken, project, "private");
        var post = (await client.InsertAsync(key, project, "posts", new { photo = bPhoto, owner_id = a.UserId })).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{post}", a.AccessToken, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(await FileExistsAsync(client, key, project, "private", bPhoto));

        // B cannot delete A's post: the refused delete queues nothing.
        var aPhoto = await client.UploadIdAsync(a.AccessToken, project, "private");
        var mine = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo = aPhoto })).GetProperty("id").GetString()!;
        var jobs = await ScalarAsync<long>(owner, JobCount, Cancel);
        Assert.False((await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{mine}", b.AccessToken, project), Cancel)).IsSuccessStatusCode);
        Assert.Equal(jobs, await ScalarAsync<long>(owner, JobCount, Cancel));
        Assert.True(await FileExistsAsync(client, key, project, "private", aPhoto));

        // One file named by two columns is deleted once.
        var both = await client.UploadIdAsync(key, project, "private");
        var album = (await client.InsertAsync(key, project, "albums", new { front = both, back = both })).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"albums/{album}", key, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(await FileExistsAsync(client, key, project, "private", both));
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.deleted"));
    }

    [Fact]
    public async Task Cascades_set_null_and_dropped_columns_and_tables_delete_no_file()
    {
        // covers: AC-9 (only a row delete of the table itself deletes files; Postgres runs cascades and drops with no row events)
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        await client.MigrateAsync(admin, project,
            CreateTable("attachments"),
            AddColumn("attachments", "post", "relation", references: "posts", onDelete: "cascade"),
            FileColumn("attachments", "file", "private", "delete"),
            SetRules("attachments", read: ["users"], create: ["users"], update: ["owner"], delete: ["owner"]),
            CreateTable("notes"),
            AddColumn("notes", "post", "relation", references: "posts", onDelete: "set_null"),
            FileColumn("notes", "file", "private", "delete"),
            SetRules("notes", read: ["users"], create: ["users"], update: ["owner"], delete: ["owner"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var attached = await client.UploadIdAsync(a.AccessToken, project, "private");
        var noted = await client.UploadIdAsync(a.AccessToken, project, "private");
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo })).GetProperty("id").GetString()!;
        var attachment = (await client.InsertAsync(a.AccessToken, project, "attachments", new { post, file = attached })).GetProperty("id").GetString()!;
        var note = (await client.InsertAsync(a.AccessToken, project, "notes", new { post, file = noted })).GetProperty("id").GetString()!;

        // Deleting the post queues one job, for the post's own photo; the cascade and the set_null queue none.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Rows(HttpMethod.Delete, $"posts/{post}", a.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, JobCount, Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(await FileExistsAsync(client, key, project, "private", photo));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Rows(HttpMethod.Get, $"attachments/{attachment}", a.AccessToken, project), Cancel)).StatusCode);
        Assert.True(await FileExistsAsync(client, key, project, "private", attached));
        var kept = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"notes/{note}", a.AccessToken, project));
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("post").ValueKind);
        Assert.Equal(noted, LinkOf(kept, "file").Id);
        Assert.True(await FileExistsAsync(client, key, project, "private", noted));

        // Dropping a delete column, and dropping a table that holds one, delete no file either.
        var other = (await client.InsertAsync(a.AccessToken, project, "posts", new { title = "x" })).GetProperty("id").GetString()!;
        var dropped = await client.UploadIdAsync(a.AccessToken, project, "private");
        await client.InsertAsync(a.AccessToken, project, "attachments", new { post = other, file = dropped });
        Assert.Equal(0L, await ScalarAsync<long>(owner, JobCount, Cancel)); // the post's job ran and left the queue
        await client.MigrateAsync(admin, project, Op("drop_column", "notes", new { column = "file" }), Op("drop_table", "attachments"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, JobCount, Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(await FileExistsAsync(client, key, project, "private", noted));
        Assert.True(await FileExistsAsync(client, key, project, "private", dropped));
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.deleted"));
    }
}
