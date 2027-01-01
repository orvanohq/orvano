using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Buckets (spec 0041, AC-2 to AC-5): create, list, read, change and delete, with their events, audit rows and limits.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageBucketTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] RepeatedTypes = ["image/png", "image/*", "image/png"];

    [Fact]
    public async Task A_developer_creates_lists_changes_and_deletes_a_bucket_with_events_and_audit_rows()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);

        var response = await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project,
            new { name = "avatars", allowed_mime_types = RepeatedTypes }), Cancel);
        var created = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Equal("/v1/storage/buckets/avatars", response.Headers.Location?.OriginalString);
        Assert.StartsWith("bkt_", created.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal(50L * 1024 * 1024, created.GetProperty("max_file_size").GetInt64());
        Assert.Equal(["image/*", "image/png"], created.GetProperty("allowed_mime_types").EnumerateArray().Select(t => t.GetString()));
        Assert.False(created.GetProperty("public").GetBoolean());

        await client.CreateBucketAsync(admin, project, new { name = "docs", @public = true });
        var listed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["avatars", "docs"], listed.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("name").GetString()));
        var one = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets/avatars", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(created.GetRawText(), one.GetRawText());

        var changed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/storage/buckets/avatars", admin, project,
            new { max_file_size = 1024, allowed_mime_types = Array.Empty<string>() }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1024, changed.GetProperty("max_file_size").GetInt64());
        Assert.Empty(changed.GetProperty("allowed_mime_types").EnumerateArray());

        // A change that changes nothing writes nothing.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/storage/buckets/avatars", admin, project, new { max_file_size = 1024 }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/avatars", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets/avatars", admin, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");

        Assert.Equal(["bucket.created -", "bucket.created -", "bucket.updated -", "bucket.deleted -"], await StorageOutboxAsync(owner, project));
        Assert.Equal(["bucket.created bucket", "bucket.created bucket", "bucket.updated bucket", "bucket.deleted bucket"], await StorageAuditAsync(owner, project));
        var deleted = Assert.Single(await StoragePayloadsAsync(owner, project, "bucket.deleted"));
        Assert.Equal(0, deleted.GetProperty("file_count").GetInt64());
        Assert.Equal("avatars", deleted.GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_list_pages_over_names_with_signs_and_digits_without_skipping_one()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);
        string[] names = ["a-z", "a0", "a1b", "a_b", "aa", "ab"];
        foreach (var name in names)
        {
            await client.CreateBucketAsync(admin, project, new { name });
        }

        var listed = new List<string>();
        string? cursor = null;
        do
        {
            var path = "/v1/storage/buckets?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, path, admin, project), Cancel), HttpStatusCode.OK, Cancel);
            listed.AddRange(page.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("name").GetString()!));
            cursor = page.GetProperty("next_cursor").GetString();
        }
        while (cursor is not null && listed.Count <= names.Length);

        Assert.Equal(names, listed);
    }

    [Theory]
    [InlineData("buckets")]
    [InlineData("Avatars")]
    [InlineData("-avatars")]
    [InlineData("a.b")]
    [InlineData("")]
    public async Task A_bad_or_reserved_name_is_refused(string name)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, new { name }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task Limits_and_types_are_checked_and_a_taken_name_conflicts()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:MaxBucketsPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);

        foreach (var body in new object[]
        {
            new { name = "a", max_file_size = 0 },
            new { name = "a", max_file_size = 2L * 1024 * 1024 * 1024 * 1024 },
            new { name = "a", allowed_mime_types = new[] { "IMAGE/PNG" } },
            new { name = "a", allowed_mime_types = new[] { "image" } },
            new { name = "a", allowed_mime_types = new[] { "*/*" } },
            new { name = "a", allowed_mime_types = Enumerable.Range(0, 101).Select(i => $"image/x{i}").ToArray() },
        })
        {
            await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, body), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }

        await client.CreateBucketAsync(admin, project, new { name = "a" });
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, new { name = "a" }), Cancel), HttpStatusCode.Conflict, "storage.bucket_exists");
        await client.CreateBucketAsync(admin, project, new { name = "b" });
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, new { name = "c" }), Cancel), HttpStatusCode.Conflict, "storage.bucket_limit_reached");

        // Another project has its own names and its own count.
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.CreateBucketAsync(admin, other, new { name = "a" });
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets/b", admin, other), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
    }

    [Fact]
    public async Task Concurrent_creates_never_pass_the_cap()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:MaxBucketsPerProject"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, new { name = $"b{i}" }), Cancel)));
        Assert.Equal(3, answers.Count(a => a.StatusCode == HttpStatusCode.Created));
        Assert.Equal(5, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_viewer_reads_but_may_not_change_and_a_dry_run_changes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Photos", Cancel);
        await client.CreateBucketAsync(admin, project, new { name = "avatars" });
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", viewer, project, new { name = "b" }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/avatars", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var dry = InProject(HttpMethod.Delete, "/v1/storage/buckets/avatars", admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var answered = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(204, answered.GetProperty("status").GetInt32());
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/storage/buckets/avatars", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        // The member pipeline relayed the outbox, so the audit rows tell what was written.
        Assert.Equal(["bucket.created bucket"], await StorageAuditAsync(owner, project));
    }
}
