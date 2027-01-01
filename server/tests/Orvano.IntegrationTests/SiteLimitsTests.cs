using System.Net;
using Npgsql;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0076, AC-2 to AC-5, AC-7 and AC-12: names, caps, the file lock, dedupe, dry runs, delete and cleanup.</summary>
public sealed class SiteLimitsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_name_is_unique_across_projects_and_racing_creates_make_one_site()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);

        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, a, new { name = "docs" }), Cancel), HttpStatusCode.UnprocessableEntity, "site.name_reserved");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, a, new { name = "Bad_Name" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, a, new { name = "a--b" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");

        var answers = await Task.WhenAll(
            client.SendAsync(Sites(HttpMethod.Post, "", admin, a, new { name = "race" }), Cancel),
            client.SendAsync(Sites(HttpMethod.Post, "", admin, b, new { name = "race" }), Cancel));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], answers.Select(r => r.StatusCode).Order());
        var loser = answers.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        await ProblemAsync(loser, HttpStatusCode.Conflict, "site.name_taken");
    }

    [Fact]
    public async Task The_site_cap_counts_per_project()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Sites:MaxPerProject"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, project, new { name = "two" }), Cancel), HttpStatusCode.Conflict, "site.limit_reached");
    }

    [Fact]
    public async Task Archive_refusals_answer_422_or_413_and_leave_no_file()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Sites:Uploads:MaxFiles"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);

        await ProblemAsync(await client.UploadAsync(admin, project, Zip(("../x.html", "x"))), HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid");
        await ProblemAsync(await client.UploadAsync(admin, project, Zip(("index.html", "x"), ("__orvano/env.js", "x"))), HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid");
        await ProblemAsync(await client.UploadAsync(admin, project, "not a zip"u8.ToArray()), HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid");
        var many = await ProblemAsync(await client.UploadAsync(admin, project, Zip(("a", "1"), ("b", "2"), ("c", "3"), ("d", "4"))), HttpStatusCode.RequestEntityTooLarge,
            "site_deployment.archive_too_large");
        Assert.Contains("Sites:Uploads:MaxFiles", many.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.UploadAsync(admin, project, Zip(("index.html", "x")), query: "?fallback=200.html"), HttpStatusCode.UnprocessableEntity,
            "site_deployment.fallback_not_found");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "/blog/deployments", admin, project, content: ArchiveForm(Zip(("index.html", "x")), "file")), Cancel),
            HttpStatusCode.UnprocessableEntity, "site_deployment.archive_invalid");
        await ProblemAsync(await client.UploadAsync(admin, project, SpaArchive(), "nope"), HttpStatusCode.NotFound, "site.not_found");

        Assert.Empty(host.SiteFilesOnDisk());
        Assert.Empty(Directory.GetFiles(Path.Combine(host.SitesRoot, "tmp")));
    }

    [Fact]
    public async Task A_redeploy_of_the_same_files_writes_no_new_blob_and_a_dry_run_writes_nothing()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);

        var first = await client.DeployAsync(admin, project, SpaArchive());
        Assert.Equal(3, first.GetProperty("file_count").GetInt32());
        Assert.Equal(3, host.SiteFilesOnDisk().Length);
        await client.DeployAsync(admin, project, SpaArchive());
        Assert.Equal(3, host.SiteFilesOnDisk().Length);
        Assert.Equal(3L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM sites.blobs", Cancel));

        var request = Sites(HttpMethod.Post, "/blog/deployments?promote=true", admin, project, content: ArchiveForm(SpaArchive("dry")));
        request.Headers.Add("Orvano-Dry-Run", "true");
        var dry = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dry.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, dry.GetProperty("status").GetInt32());
        Assert.True(dry.GetProperty("result").GetProperty("production").GetBoolean());
        Assert.Equal(3, host.SiteFilesOnDisk().Length);
        Assert.Equal(2L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.Empty(Directory.GetFiles(Path.Combine(host.SitesRoot, "tmp")));
    }

    [Fact]
    public async Task The_stored_byte_quota_and_the_deployment_cap_are_refused()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Sites:Deployments:MaxPerSite"] = "2",
            ["Sites:Uploads:MaxStoredMbPerProject"] = "512",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        var site = (await client.CreateSiteAsync(admin, project)).GetProperty("id").GetString()!;

        // Plant a stored blob row 1 KiB short of the 512 MiB quota rather than upload half a gigabyte.
        await ExecuteAsync(postgres.SuperuserFor(owner), "INSERT INTO sites.blobs (site_id, sha256, project_id, size, created_at) VALUES ($1, $2, $3, $4, now())", Cancel,
            SiteId.Parse(site, null).Value, new byte[32], ProjectId.Parse(project, null).Value, (512L * 1024 * 1024) - 1024);
        await client.DeployAsync(admin, project, Zip(("index.html", new string('a', 1000))));
        var full = await ProblemAsync(await client.UploadAsync(admin, project, Zip(("index.html", new string('b', 1000)))), HttpStatusCode.Conflict, "site.storage_limit_reached");
        Assert.Contains("MaxStoredMbPerProject", full.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Single(host.SiteFilesOnDisk());

        await client.DeployAsync(admin, project, Zip(("index.html", "small")));
        await ProblemAsync(await client.UploadAsync(admin, project, Zip(("index.html", "third"))), HttpStatusCode.Conflict, "site_deployment.limit_reached");
    }

    [Fact]
    public async Task A_second_upload_while_the_site_lock_is_held_is_refused_busy()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        var site = (await client.CreateSiteAsync(admin, project)).GetProperty("id").GetString()!;

        await using (var holder = new NpgsqlConnection(owner))
        {
            await holder.OpenAsync(Cancel);
            await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended($1, 0))", holder) { Parameters = { new() { Value = "orvano.sites.files:" + site } } })
            {
                await take.ExecuteNonQueryAsync(Cancel);
            }

            using var busy = await client.UploadAsync(admin, project, SpaArchive());
            await ProblemAsync(busy, HttpStatusCode.TooManyRequests, "site_deployment.upload_busy");
            Assert.Equal("5", busy.Headers.RetryAfter!.ToString());

            // A pooled connection keeps its session locks until it is reset, so unlock by hand.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended($1, 0))", holder) { Parameters = { new() { Value = "orvano.sites.files:" + site } } };
            await release.ExecuteNonQueryAsync(Cancel);
        }

        await client.DeployAsync(admin, project, SpaArchive());
    }

    [Fact]
    public async Task An_upload_in_flight_never_lands_on_a_new_site_of_the_same_name()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        var old = (await client.CreateSiteAsync(admin, project)).GetProperty("id").GetString()!;

        using var content = new PausedContent(ArchiveForm(SpaArchive()));
        var upload = client.SendAsync(Sites(HttpMethod.Post, "/blog/deployments?promote=true", admin, project, content: content), Cancel);

        // Once the upload holds the old site's file lock it has found that site and waits for the rest of the body.
        for (var i = 0; await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted "
            + "AND ((classid::bigint << 32) | objid::bigint) = hashtextextended($1, 0)", Cancel, "orvano.sites.files:" + old) == 0; i++)
        {
            Assert.True(i < 400, "The upload never took the site's file lock.");
            await Task.Delay(25, Cancel);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Sites(HttpMethod.Delete, "/blog", admin, project), Cancel)).StatusCode);
        await client.CreateSiteAsync(admin, project);
        content.Resume();

        await ProblemAsync(await upload, HttpStatusCode.NotFound, "site.not_found");
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.Empty(host.SiteFilesOnDisk());
    }

    [Fact]
    public async Task A_nextjs_source_counts_its_tar_against_the_source_cap()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Sites:Builds:MaxSourceMb"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateNextSiteAsync(admin, project);

        // 1,100 files of one byte: about 1 KiB of files, and 1 KiB of tar for each.
        var source = Zip([("package.json", "{}"), .. Enumerable.Range(0, 1100).Select(i => ($"app/f{i}.js", "1"))]);
        var refused = await ProblemAsync(await client.UploadAsync(admin, project, source, "shop"), HttpStatusCode.RequestEntityTooLarge, "site_deployment.archive_too_large");
        Assert.Contains("Sites:Builds:MaxSourceMb", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.SitesRoot, "tmp")));
    }

    [Fact]
    public async Task A_read_of_a_projects_deployments_has_an_index_of_every_row()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        var indexes = await ColumnAsync(postgres.SuperuserFor(owner),
            "SELECT indexname || ': ' || indexdef FROM pg_indexes WHERE schemaname = 'sites' AND tablename = 'deployments' AND indexdef LIKE '%(project_id)%' ORDER BY indexname", Cancel);

        Assert.Equal(["ix_deployments_active_project_id", "ix_deployments_project_id"], indexes.Select(i => i.Split(':')[0]));
        Assert.Contains(" WHERE ", indexes[0], StringComparison.Ordinal);
        Assert.DoesNotContain(" WHERE ", indexes[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_a_site_stops_its_routes_at_once_and_the_job_removes_its_folder()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var id = (await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true")).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync("blog")).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Sites(HttpMethod.Delete, "/blog", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync(PreviewLabel(id))).Status);
        Assert.Contains("site.deleted", await SiteOutboxAsync(owner, project));
        Assert.NotEmpty(host.SiteFilesOnDisk());

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(host.SiteFilesOnDisk());

        // The name is free again at once.
        await client.CreateSiteAsync(admin, project);
    }

    [Fact]
    public async Task Deleting_the_project_removes_its_rows_and_files()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        var keep = await client.CreateProjectIdAsync(admin, "Keep", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.CreateSiteAsync(admin, keep, "kept");
        await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true");
        await client.DeployAsync(admin, keep, SpaArchive("kept"), "kept", "?promote=true");

        await host.Consumers().RunConsumerOnceAsync("sites_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("sites_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM sites.sites", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Equal(3, host.SiteFilesOnDisk().Length);
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync("kept")).Status);
    }

    [Fact]
    public async Task The_sweep_deletes_day_old_orphans_and_keeps_named_and_fresh_files()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true");
        var named = host.SiteFilesOnDisk();
        Assert.Equal(3, named.Length);

        var old = DateTime.UtcNow.AddDays(-2);
        var blobs = Path.GetDirectoryName(Path.GetDirectoryName(named[0]))!;
        var projectFolder = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(blobs)))!;
        string Plant(string path, DateTime? at = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "orphan");
            File.SetLastWriteTimeUtc(path, at ?? DateTime.UtcNow);
            return path;
        }

        var oldOrphan = Plant(Path.Combine(blobs, "ab", new string('a', 64)), old);
        var freshOrphan = Plant(Path.Combine(blobs, "cd", new string('c', 64)));
        var goneSite = Path.Combine(projectFolder, "sites", Guid.NewGuid().ToString("N"));
        Plant(Path.Combine(goneSite, "blobs", "ef", new string('e', 64)), old);
        Directory.SetLastWriteTimeUtc(goneSite, old);
        var goneProject = Path.Combine(host.SitesRoot, "projects", Guid.NewGuid().ToString("N"));
        Plant(Path.Combine(goneProject, "sites", "x", "blobs", "ab", new string('b', 64)), old);
        Directory.SetLastWriteTimeUtc(goneProject, old);
        var oldTemp = Plant(Path.Combine(host.SitesRoot, "tmp", "left.zip"), old);
        var freshTemp = Plant(Path.Combine(host.SitesRoot, "tmp", "running.zip"));

        await host.EnqueueJobAsync(Orvano.Modules.Sites.SitesJobs.Sweep, Orvano.Infrastructure.Pipeline.NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.All(named, path => Assert.True(File.Exists(path), path));
        Assert.False(File.Exists(oldOrphan));
        Assert.True(File.Exists(freshOrphan));
        Assert.False(Directory.Exists(goneSite));
        Assert.False(Directory.Exists(goneProject));
        Assert.False(File.Exists(oldTemp));
        Assert.True(File.Exists(freshTemp));
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync("blog")).Status);
    }

    /// <summary>A body that sends its first 64 bytes, then waits for <see cref="Resume"/>.</summary>
    private sealed class PausedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PausedContent(HttpContent inner)
        {
            _inner = inner;
            Headers.ContentType = inner.Headers.ContentType;
        }

        public void Resume() => _resume.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var body = await _inner.ReadAsByteArrayAsync(Cancel);
            await stream.WriteAsync(body.AsMemory(0, 64), Cancel);
            await stream.FlushAsync(Cancel);
            await _resume.Task.WaitAsync(TimeSpan.FromSeconds(60), Cancel);
            await stream.WriteAsync(body.AsMemory(64), Cancel);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
