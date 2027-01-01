using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// A number in stored JSON has at most 1,000 digits, its exponent written out, and all of them together make a body, a
/// default or metadata at most four times its own limit, wherever a caller's JSON is kept (spec 0032, AC-3; spec 0028,
/// "Operations"; spec 0041, AC-7). JSON stored before these limits still reads.
/// </summary>
public sealed class NumberSizeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("1e1000")]
    [InlineData("-1e-1000")]
    public async Task A_longer_number_is_a_validation_failure_in_every_row_write_and_json_default(string number)
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("meta", "json")));
        var id = (await client.InsertAsync(key, project, "posts", new { title = "a" })).GetProperty("id").GetString();
        var body = "{\"meta\":{\"a\":[" + number + "]}}";

        (HttpMethod Method, string Path, string Body)[] writes =
        [
            (HttpMethod.Post, "posts", body),
            (HttpMethod.Patch, $"posts/{id}", body),
            (HttpMethod.Post, "posts/bulk", "{\"rows\":[" + body + "]}"),
            (HttpMethod.Post, "transactions", "{\"steps\":[{\"op\":\"create\",\"table\":\"posts\",\"data\":" + body + "}]}"),
            (HttpMethod.Post, "transactions", "{\"steps\":[{\"op\":\"create_many\",\"table\":\"posts\",\"rows\":[" + body + "]}]}"),
            (HttpMethod.Post, "transactions", "{\"steps\":[{\"op\":\"update\",\"table\":\"posts\",\"row_id\":\"" + id + "\",\"data\":" + body + "}]}"),
        ];
        foreach (var (method, path, sent) in writes)
        {
            var problem = await ProblemAsync(await client.SendAsync(RawRows(method, path, key, project, sent), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("invalid_value", problem.GetProperty("errors")[0].GetProperty("code").GetString());
        }

        using var value = JsonDocument.Parse(number);
        await ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("posts", "more", "json", @default: value.RootElement)]),
            HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Theory]
    [InlineData("1e1000")]
    [InlineData("-1e-1000")]
    public async Task A_longer_number_is_a_validation_failure_in_every_metadata_write(string number)
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();
        var metadata = "{\"a\":[" + number + "]}";
        using var change = new StringContent("{\"metadata\":" + metadata + "}", Encoding.UTF8, "application/json");

        foreach (var request in (HttpRequestMessage[])
            [
                Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, metadata: metadata)),
                Files(HttpMethod.Patch, $"photos/files/{id}", key, project, content: change),
                UploadTestSupport.Create(key, project, 10, UploadTestSupport.Metadata(("filename", "a"), ("metadata", metadata))),
            ])
        {
            await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }
    }

    [Fact]
    public async Task Every_double_and_a_number_at_the_limit_are_kept()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("meta", "json")));

        foreach (var number in (string[])["1e999", "1e-999", "1.7976931348623157e308", "4.9406564584124654e-324", "0", "-12.50"])
        {
            var row = await client.RowsJsonAsync(RawRows(HttpMethod.Post, "posts", key, project, "{\"meta\":" + number + "}"), HttpStatusCode.Created);

            Assert.InRange(row.GetProperty("meta").GetRawText().Count(char.IsAsciiDigit), 1, 1000);
        }
    }

    [Fact]
    public async Task Numbers_that_make_a_body_a_default_or_metadata_over_four_times_its_limit_are_a_validation_failure()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("meta", "json"), ("more", "json")));
        var id = (await client.InsertAsync(key, project, "posts", new { title = "a" })).GetProperty("id").GetString();

        // Each half fits the body's 4 MiB, both together do not: they count together over columns, rows and steps.
        var half = "{\"meta\":" + Numbers("1e999", 2_500) + "}";
        var whole = "{\"meta\":" + Numbers("1e999", 2_500) + ",\"more\":" + Numbers("1e999", 2_500) + "}";
        await client.RowsJsonAsync(RawRows(HttpMethod.Post, "posts?select=id", key, project, half), HttpStatusCode.Created);
        (HttpMethod Method, string Path, string Body)[] writes =
        [
            (HttpMethod.Post, "posts", whole),
            (HttpMethod.Patch, $"posts/{id}", whole),
            (HttpMethod.Post, "posts/bulk", "{\"rows\":[" + half + "," + half + "]}"),
            (HttpMethod.Post, "transactions", "{\"steps\":[{\"op\":\"create\",\"table\":\"posts\",\"data\":" + half + "},{\"op\":\"update\",\"table\":\"posts\",\"row_id\":\"" + id + "\",\"data\":" + half + "}]}"),
        ];
        foreach (var (method, path, sent) in writes)
        {
            await TooLargeAsync(client, RawRows(method, path, key, project, sent), "body");
        }

        Assert.Equal(2, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "posts/count", key, project))).GetProperty("count").GetInt64());

        // A default has 10,000 characters, metadata 8 KiB.
        using (var value = JsonDocument.Parse(Numbers("1e999", 41)))
        {
            var problem = await ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("posts", "extra", "json", @default: value.RootElement)]),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("too_large", problem.GetProperty("errors")[0].GetProperty("code").GetString());
        }

        var (files, filesKey) = await client.StorageProjectAsync(admin);
        var file = (await client.UploadAsync(filesKey, files, Png)).GetProperty("id").GetString();
        var metadata = "{\"a\":" + Numbers("1e999", 33) + "}";
        using var change = new StringContent("{\"metadata\":" + metadata + "}", Encoding.UTF8, "application/json");
        await TooLargeAsync(client, Files(HttpMethod.Post, "photos/files", filesKey, files, content: Form(Png, metadata: metadata)), "metadata");
        await TooLargeAsync(client, Files(HttpMethod.Patch, $"photos/files/{file}", filesKey, files, content: change), "metadata");
        await TooLargeAsync(client, UploadTestSupport.Create(filesKey, files, 10, UploadTestSupport.Metadata(("filename", "a"), ("metadata", metadata))), "metadata");
    }

    [Fact]
    public async Task Ordinary_doubles_fill_a_body_a_default_and_metadata_to_their_limits()
    {
        const string Double = "1.234e-10";
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("meta", "json")));

        var body = "{\"meta\":" + Numbers(Double, (1_048_576 - 20) / 10) + "}";
        Assert.InRange(body.Length, 1_048_500, 1_048_576);
        await client.RowsJsonAsync(RawRows(HttpMethod.Post, "posts?select=id", key, project, body), HttpStatusCode.Created);

        using (var value = JsonDocument.Parse(Numbers(Double, 999)))
        {
            await client.PlannedAsync(admin, project, AddColumn("posts", "extra", "json", @default: value.RootElement));
        }

        var (files, filesKey) = await client.StorageProjectAsync(admin);
        await client.UploadAsync(filesKey, files, Png, metadata: "{\"a\":" + Numbers(Double, 818) + "}");
    }

    [Fact]
    public async Task A_longer_number_stored_before_the_limit_still_reads_and_the_rest_of_its_row_or_file_changes()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("meta", "json")));
        var row = (await client.InsertAsync(key, project, "posts", new { title = "a" })).GetProperty("id").GetString();
        var projectId = ProjectId.Parse(project, null);
        await ExecuteAsync(owner, $"UPDATE \"{ProjectSchema.SchemaName(projectId, DatabaseId.DefaultOf(projectId))}\".\"posts\" SET meta = '[1e2000]'", Cancel);

        var changed = await client.RowsJsonAsync(RawRows(HttpMethod.Patch, $"posts/{row}", key, project, """{"title":"b"}"""));
        Assert.Equal("b", changed.GetProperty("title").GetString());
        Assert.Equal(2003, Assert.Single(await client.ListAsync(key, project, "posts")).GetProperty("meta").GetRawText().Length);

        var (files, filesKey) = await client.StorageProjectAsync(admin);
        var file = (await client.UploadAsync(filesKey, files, Png)).GetProperty("id").GetString();
        await ExecuteAsync(owner, "UPDATE storage.files SET metadata = '{\"a\":1e2000}'", Cancel);

        var renamed = await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"photos/files/{file}", filesKey, files, new { name = "b.png" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("b.png", renamed.GetProperty("name").GetString());
        var read = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{file}", filesKey, files), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2001, read.GetProperty("metadata").GetProperty("a").GetRawText().Length);
    }

    private static string Numbers(string number, int count) => "[" + string.Join(',', Enumerable.Repeat(number, count)) + "]";

    private static async Task TooLargeAsync(HttpClient client, HttpRequestMessage request, string field)
    {
        var problem = await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal((field, "too_large"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
    }
}
