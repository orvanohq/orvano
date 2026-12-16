using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FileColumnTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0094, AC-4 and AC-19: the per project cap on databases, and file columns in a database other than <c>default</c>.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class DatabaseLimitsAndFilesTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-4
    [Fact]
    public async Task A_project_holds_at_most_the_cap_and_two_creates_of_one_name_never_both_pass()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Databases:MaxPerProject"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin);

        // Two creates of one name at once: one makes it, the other learns it exists.
        var both = await Task.WhenAll(CreateAsync(client, key, project, "shop"), CreateAsync(client, key, project, "shop"));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], both.Select(r => r.StatusCode).Order());
        await ProblemAsync(both.Single(r => r.StatusCode == HttpStatusCode.Conflict), HttpStatusCode.Conflict, "db.database_exists");

        // default and shop count; a third fits, a fourth answers db.limit_reached and makes nothing.
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, key, project, "reports")).StatusCode);
        await ProblemAsync(await CreateAsync(client, key, project, "extra"), HttpStatusCode.Conflict, "db.limit_reached");
        var list = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/databases", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["default", "reports", "shop"], list.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
    }

    // covers: AC-19
    [Fact]
    public async Task A_file_column_in_another_database_checks_links_and_deletes_its_files()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.FileProjectAsync(admin);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(client, key, project, "media")).StatusCode);
        await MigrateInAsync(client, admin, project, "media", CreateTable("photos"), FileColumn("photos", "image", "private", "delete"));

        // The bucket check runs at plan time in this database too.
        var plan = await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/media/migrations", admin, project,
            new { operations = new[] { FileColumn("photos", "thumb", "nope") } }), Cancel);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plan.StatusCode);

        // A file of the column's bucket is taken and answered as a link; one of another bucket is not.
        var image = await client.UploadIdAsync(key, project, "private");
        var cover = await client.UploadIdAsync(key, project, "public");
        await ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/media/photos", key, project, new { image = cover }), Cancel),
            HttpStatusCode.UnprocessableEntity, "db.file_not_found");
        var row = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/media/photos", key, project, new { image }), Cancel), HttpStatusCode.Created, Cancel);
        var (id, url, _) = LinkOf(row, "image");
        Assert.Equal(image, id);
        Assert.NotNull(url);

        // Deleting the row queues the job with its database, and the file goes when it runs.
        var rowId = row.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, $"/v1/db/media/photos/{rowId}", key, project), Cancel)).StatusCode);
        Assert.Equal(["media"], await ColumnAsync(owner, "SELECT payload->>'database' FROM core.jobs WHERE kind = 'storage.delete_row_files'", Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Files(HttpMethod.Get, $"private/files/{image}", key, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Files(HttpMethod.Get, $"public/files/{cover}", key, project), Cancel)).StatusCode);
    }

    private static Task<HttpResponseMessage> CreateAsync(HttpClient client, string key, string project, string name) =>
        client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name }), Cancel);

    private static async Task MigrateInAsync(HttpClient client, TestSession admin, string project, string database, params object[] operations)
    {
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations", admin, project, new { operations }), Cancel),
            HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
    }
}
