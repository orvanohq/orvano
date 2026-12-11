using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FileColumnTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0051: the file column's bucket, its <c>fil_</c> values and the link every answer carries (AC-1 to AC-7).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class FileColumnTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ManualClock Now() => new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    [Fact]
    public async Task A_file_column_holds_a_fil_id_and_answers_a_link_the_reader_may_use()
    {
        var clock = Now();
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var photo = await client.UploadIdAsync(a.AccessToken, project, "private");
        var cover = await client.UploadIdAsync(a.AccessToken, project, "public", "c.png");

        var created = await client.InsertAsync(a.AccessToken, project, "posts", new { title = "hello", photo, cover });
        var post = created.GetProperty("id").GetString()!;

        // The writer gets a signed link to its private file, ending on the next five minute step past one hour.
        var (id, url, expiresAt) = LinkOf(created, "photo");
        Assert.Equal(photo, id);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var expires = (now + 3600 + 299) / 300 * 300;
        Assert.Matches($"^{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/private/{photo}\\?expires={expires}&signature=[A-Za-z0-9_-]{{43}}$", url);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture), expiresAt);
        using (var served = await client.GetAsync(PathOf(url!), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync(Cancel));
        }

        // A public bucket answers its plain link and no expiry.
        var (coverId, coverUrl, coverExpires) = LinkOf(created, "cover");
        Assert.Equal(cover, coverId);
        Assert.Equal($"{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/public/{cover}", coverUrl);
        Assert.Null(coverExpires);

        // B may read the row but not A's private file: the ID stays, the link is null.
        var seen = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"posts/{post}", b.AccessToken, project));
        Assert.Equal((photo, null, null), LinkOf(seen, "photo"));
        Assert.Equal(coverUrl, LinkOf(seen, "cover").Url);

        // A list answers the same links; a server key bypasses the bucket's rules.
        var listed = Assert.Single(await client.ListAsync(a.AccessToken, project, "posts"));
        Assert.Equal(url, LinkOf(listed, "photo").Url);
        var byKey = Assert.Single(await client.ListAsync(key, project, "posts?select=photo"));
        Assert.Equal(url, LinkOf(byKey, "photo").Url);
        Assert.Equal(["photo"], byKey.EnumerateObject().Select(p => p.Name));

        // A filter takes the fil_ ID.
        Assert.Single(await client.ListAsync(a.AccessToken, project, $"posts?filter=photo.eq.{photo}"));
        Assert.Empty(await client.ListAsync(a.AccessToken, project, $"posts?filter=photo.neq.{photo}"));
        await client.RowsProblemAsync(Rows(HttpMethod.Get, $"posts?filter=photo.gt.{photo}", a.AccessToken, project), HttpStatusCode.BadRequest, "request.validation_failed");

        // Clearing the column answers null, not a link object.
        var cleared = await client.RowsJsonAsync(Rows(HttpMethod.Patch, $"posts/{post}", a.AccessToken, project, new { photo = (string?)null }));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("photo").ValueKind);
    }

    [Fact]
    public async Task A_write_names_only_a_file_of_the_columns_bucket_that_the_writer_may_read()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        var (other, otherKey) = await client.FileProjectAsync(admin, "Other");
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var aPhoto = await client.UploadIdAsync(a.AccessToken, project, "private");
        var aCover = await client.UploadIdAsync(a.AccessToken, project, "public");
        var elsewhere = await client.UploadIdAsync(otherKey, other, "private");

        // Another user's private file, a file of another bucket, another project's file and an unknown ID all answer the same 422.
        foreach (var (bearer, row) in new (string, object)[]
        {
            (b.AccessToken, new { photo = aPhoto }),
            (a.AccessToken, new { photo = aCover }),
            (a.AccessToken, new { photo = elsewhere }),
            (key, new { photo = elsewhere }),
            (a.AccessToken, new { photo = Wire.Ids.FileId.New().ToString() }),
        })
        {
            var problem = await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", bearer, project, row), HttpStatusCode.UnprocessableEntity, "db.file_not_found");
            Assert.Equal(["body photo not_found"], Errors(problem));
        }

        // A bulk insert names the row; a value that is not a fil_ ID is a 400.
        var bulk = await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts/bulk", b.AccessToken, project,
            new { rows = new object[] { new { title = "ok" }, new { photo = aPhoto } } }), HttpStatusCode.UnprocessableEntity, "db.file_not_found");
        Assert.Equal(["body rows[1].photo not_found"], Errors(bulk));
        await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", a.AccessToken, project, new { photo = Wire.Ids.UserId.New().ToString() }), HttpStatusCode.BadRequest, "request.validation_failed");
        await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", a.AccessToken, project, new { photo = 7 }), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Empty(await client.ListAsync(key, project, "posts"));

        // The owner writes its own file, an update checks again, and a key writes any file of the bucket.
        var post = (await client.InsertAsync(a.AccessToken, project, "posts", new { photo = aPhoto })).GetProperty("id").GetString()!;
        var bPhoto = await client.UploadIdAsync(b.AccessToken, project, "private");
        await client.RowsProblemAsync(Rows(HttpMethod.Patch, $"posts/{post}", a.AccessToken, project, new { photo = bPhoto }), HttpStatusCode.UnprocessableEntity, "db.file_not_found");
        Assert.Equal(bPhoto, LinkOf(await client.InsertAsync(key, project, "posts", new { photo = bPhoto }), "photo").Id);
    }

    [Fact]
    public async Task Planning_a_file_column_needs_an_existing_bucket()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.FileProjectAsync(admin);

        var missing = await ApiTestHost.ProblemAsync(await client.PlanAsync(admin, project, [FileColumn("posts", "scan", "nope")]), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Contains("body operations[0].bucket bucket_not_found", Errors(missing));
        var none = await ApiTestHost.ProblemAsync(await client.PlanAsync(admin, project, [FileColumn("posts", "scan", null)]), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains(Errors(none), e => e.EndsWith(".bucket required", StringComparison.Ordinal));
        var dry = await ApiTestHost.ProblemAsync(await client.PlanAsync(admin, project, [FileColumn("posts", "scan", "nope")], dryRun: true), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Contains("body operations[0].bucket bucket_not_found", Errors(dry));
        await ApiTestHost.ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("posts", "n", "text"), Op("alter_column", "posts", new { column = "title", bucket = "private" })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");

        // A bucket deleted between plan and apply refuses the apply.
        await client.CreateBucketAsync(admin, project, new { name = "later" });
        var plan = await client.PlannedAsync(admin, project, FileColumn("posts", "scan", "later"));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Console(HttpMethod.Delete, "/later", admin, project), Cancel)).StatusCode);
        var refused = await ApiTestHost.ProblemAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Contains("body operations[0].bucket bucket_not_found", Errors(refused));

        // The schema document shows the bucket and on_row_delete on file columns only.
        var schema = await client.SchemaAsync(admin, project);
        var columns = schema.GetProperty("tables").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "posts").GetProperty("columns").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal("private", columns["photo"].GetProperty("bucket").GetString());
        Assert.Equal("delete", columns["photo"].GetProperty("on_row_delete").GetString());
        Assert.Equal("keep", columns["cover"].GetProperty("on_row_delete").GetString());
        Assert.False(columns["title"].TryGetProperty("bucket", out _));
        Assert.False(columns["title"].TryGetProperty("on_row_delete", out _));
        Assert.False(columns.ContainsKey("scan"));
    }

    [Fact]
    public async Task Turning_on_delete_for_an_existing_table_is_destructive_and_needs_confirm()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.FileProjectAsync(admin);

        var plan = await client.PlannedAsync(admin, project, Op("alter_column", "posts", new { column = "cover", on_row_delete = "delete" }));
        Assert.Empty(plan.GetProperty("sql").EnumerateArray());
        Assert.Equal(["posts.cover"], plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains(plan.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("kind").GetString() == "destructive");
        await ApiTestHost.ProblemAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!), HttpStatusCode.UnprocessableEntity, "db.confirmation_required");
        Assert.Equal(HttpStatusCode.OK, (await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!, ["posts.cover"])).StatusCode);

        // Back to keep, or a column on a new table, needs nothing.
        var back = await client.PlannedAsync(admin, project, Op("alter_column", "posts", new { column = "cover", on_row_delete = "keep" }));
        Assert.Empty(back.GetProperty("confirm").EnumerateArray());
        var fresh = await client.PlannedAsync(admin, project, CreateTable("albums"), FileColumn("albums", "art", "private", "delete"));
        Assert.Empty(fresh.GetProperty("confirm").EnumerateArray());

        // Nothing changed is no change.
        await ApiTestHost.ProblemAsync(await client.PlanAsync(admin, project, [Op("alter_column", "posts", new { column = "photo", on_row_delete = "delete", bucket = "private" })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
    }
}
