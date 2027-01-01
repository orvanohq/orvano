using System.Net;
using System.Text;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0041, AC-7 to AC-10: size, type and name limits, malformed bodies, and nothing left on disk after a refusal.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageLimitTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] ImagesAndPdf = ["image/*", "application/pdf"];

    private static readonly string[] PngOnly = ["image/png"];

    private async Task<(OrvanoAppFactory Host, HttpClient Client, string Owner, string Project, string Key)> StartAsync(object? bucket = null)
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, bucket);
        return (host, client, owner, project, key);
    }

    private static void NothingLeft(OrvanoAppFactory host)
    {
        Assert.Empty(host.Blobs());
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task A_file_at_the_limit_and_an_empty_file_are_accepted_and_one_byte_over_is_refused()
    {
        var (host, client, owner, project, key) = await StartAsync(new { name = "photos", max_file_size = 1000 });
        await using var _h = host;
        using var _c = client;

        Assert.Equal(1000, (await client.UploadAsync(key, project, new byte[1000], "a.bin", "application/octet-stream")).GetProperty("size").GetInt64());
        var empty = await client.UploadAsync(key, project, [], "e.bin", "application/octet-stream");
        Assert.Equal(0, empty.GetProperty("size").GetInt64());
        Assert.Equal(Sha256([]), empty.GetProperty("sha256").GetString());
        var before = host.Blobs();

        // Content-Length within limit plus overhead, so the refusal comes while streaming.
        var over = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(new byte[1001], "b.bin", "application/octet-stream")), Cancel);
        var problem = await ProblemAsync(over, HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        Assert.Contains("1000", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("max_file_size", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.True(over.Headers.ConnectionClose);
        Assert.Equal(before, host.Blobs());
        Assert.Empty(host.Staged());
        Assert.Equal(2, (await StorageOutboxAsync(owner, project)).Count(e => e.StartsWith("storage.file.created", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_content_length_over_the_limit_is_refused_before_reading_and_a_chunked_body_is_cut_off()
    {
        var (host, client, _, project, key) = await StartAsync(new { name = "photos", max_file_size = 1000 });
        await using var _h = host;
        using var _c = client;

        var big = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(new byte[200_000], "b.bin", "application/octet-stream")), Cancel);
        await ProblemAsync(big, HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");

        var chunked = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: new ChunkedContent(Form(new byte[5000], "c.bin", "application/octet-stream"))), Cancel);
        await ProblemAsync(chunked, HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        var fits = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: new ChunkedContent(Form(new byte[999], "d.bin", "application/octet-stream"))), Cancel);
        Assert.Equal(HttpStatusCode.Created, fits.StatusCode);
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task The_server_limit_wins_over_a_larger_bucket_limit_and_names_its_setting()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:MaxUploadSize"] = "1048576" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", max_file_size = 10 * 1048576 });

        var problem = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project,
            content: new ChunkedContent(Form(new byte[1048577], "b.bin", "application/octet-stream"))), Cancel), HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        Assert.Contains("Storage:MaxUploadSize", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        NothingLeft(host);
    }

    [Fact]
    public async Task The_sniffed_type_wins_and_the_allow_list_refuses_what_does_not_match()
    {
        var (host, client, _, project, key) = await StartAsync(new { name = "photos", allowed_mime_types = ImagesAndPdf });
        await using var _h = host;
        using var _c = client;

        // A PNG declared as a PDF is stored as a PNG; a PDF declared as an image is stored as a PDF.
        Assert.Equal("image/png", (await client.UploadAsync(key, project, Png, "x.pdf", "application/pdf")).GetProperty("mime_type").GetString());
        Assert.Equal("application/pdf", (await client.UploadAsync(key, project, Encoding.ASCII.GetBytes("%PDF-1.7\n..."), "x.png", "image/png")).GetProperty("mime_type").GetString());
        var count = host.Blobs().Count;

        // A ZIP declared as an image is a container whose declared type is not of a compatible family: it is stored as
        // application/zip, which the list refuses.
        var zip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0 };
        var refused = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(zip, "cat.png", "image/png")), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");
        Assert.Contains("application/zip", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form([1, 2, 3], "x.txt", "text/plain")), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form([1, 2, 3], "x", null)), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");
        Assert.Equal(count, host.Blobs().Count);
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task A_container_keeps_a_compatible_declared_type_and_a_bad_declared_type_becomes_octet_stream()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var zip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0 };
        const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

        Assert.Equal(Docx, (await client.UploadAsync(key, project, zip, "a.docx", Docx)).GetProperty("mime_type").GetString());
        Assert.Equal("application/zip", (await client.UploadAsync(key, project, zip, "a.zip", "text/plain")).GetProperty("mime_type").GetString());
        Assert.Equal("text/csv", (await client.UploadAsync(key, project, [1, 2], "a.csv", "Text/CSV; charset=utf-8")).GetProperty("mime_type").GetString());
        Assert.Equal("application/octet-stream", (await client.UploadAsync(key, project, [1, 2], "a", "nonsense")).GetProperty("mime_type").GetString());
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\x")]
    [InlineData("a/../../b")]
    [InlineData("/abs")]
    [InlineData("trailing/")]
    [InlineData("a//b")]
    [InlineData("./a")]
    [InlineData("nul\0byte")]
    [InlineData("tab\there")]
    public async Task A_name_that_could_walk_a_path_is_refused_and_writes_nothing(string name)
    {
        var (host, client, owner, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, name: name)), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        NothingLeft(host);
        Assert.Equal(["bucket.created -"], await StorageOutboxAsync(owner, project));
    }

    [Fact]
    public async Task Names_that_only_look_like_paths_are_stored_as_text_inside_the_project_folder()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        foreach (var name in new[] { "%2e%2e/x", "...", "a/..b/c", "C:\u2215windows" })
        {
            Assert.Equal(name, (await client.UploadAsync(key, project, Png, name: name)).GetProperty("name").GetString());
        }

        // The multipart file name is the default name; a path in it is refused like a name part.
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, fileName: "../evil.png")), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(4, host.Blobs().Count);
        Assert.All(host.Blobs(), b => Assert.StartsWith(Path.Combine("projects", project) + Path.DirectorySeparatorChar, b, StringComparison.Ordinal));
        var outside = Directory.EnumerateFileSystemEntries(host.StorageRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        // Spec 0049 adds the image transform cache beside them.
        Assert.Equal(["cache", "projects", "tmp"], outside);
    }

    [Fact]
    public async Task Malformed_uploads_answer_upload_invalid_and_leave_nothing()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        async Task InvalidAsync(HttpContent content) =>
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: content), Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");

        // A body that is not multipart reaches the handler (the route takes any content type) and is refused there.
        await InvalidAsync(new StringContent("""{"name":"x"}""", Encoding.UTF8, "application/json"));
        await InvalidAsync(new ByteArrayContent(Png));
        var bytes = new ByteArrayContent(Png);
        bytes.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("multipart/form-data");
        await InvalidAsync(bytes);

        var noFile = new MultipartFormDataContent { { new StringContent("x"), "name" } };
        await InvalidAsync(noFile);

        var twoFiles = Form(Png);
        twoFiles.Add(new ByteArrayContent(Png), "file", "b.png");
        await InvalidAsync(twoFiles);

        var unknown = Form(Png);
        unknown.Add(new StringContent("x"), "color");
        await InvalidAsync(unknown);

        var repeated = Form(Png, name: "a");
        repeated.Add(new StringContent("b"), "name");
        await InvalidAsync(repeated);

        var tooMany = Form(Png, name: "a", metadata: "{}", ownerId: "usr_01jdzx1qxq5z9w3f8w2v0m7k6c");
        tooMany.Add(new StringContent("x"), "extra");
        await InvalidAsync(tooMany);

        var hugeText = Form(Png, name: new string('a', 40_000));
        await InvalidAsync(hugeText);

        var longBoundary = new MultipartFormDataContent(new string('b', 70));
        longBoundary.Headers.ContentType!.Parameters.Single(p => p.Name == "boundary").Value = new string('b', 71);
        await InvalidAsync(longBoundary);

        NothingLeft(host);
    }

    [Fact]
    public async Task Bad_metadata_and_owner_ids_are_refused_as_validation_failures()
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        string Nested(int depth) => new string('[', depth - 1).Insert(0, "{\"a\":") + "1" + new string(']', depth - 1) + "}";
        foreach (var (metadata, ownerId) in new (string?, string?)[]
        {
            ("[1,2]", null),
            ("\"text\"", null),
            ("{not json", null),
            ("{\"a\":\"" + new string('x', 9000) + "\"}", null),
            (Nested(40), null),
            (null, "prj_01jdzx1qxq5z9w3f8w2v0m7k6c"),
            (null, "usr_nope"),
        })
        {
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, metadata: metadata, ownerId: ownerId)), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
        }

        Assert.Equal("""{"a":[[1]]}""", (await client.UploadAsync(key, project, Png, metadata: """{"a":[[1]]}""")).GetProperty("metadata").GetRawText());
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
    }

    [Theory]
    [InlineData("""{"a":"x\u0000y"}""")]
    [InlineData("""{"a":{"b\u0000":[1]}}""")]
    [InlineData("""{"a":["\ud800"]}""")]
    [InlineData("""{"\udc00":1}""")]
    [InlineData("""{"a":1e200000}""")]
    [InlineData("""{"a":[{"b":-1e-20000}]}""")]
    [InlineData("""{"a":1e99999999999999999999}""")]
    public async Task Metadata_with_text_or_a_number_postgres_cannot_hold_is_a_validation_failure_everywhere(string metadata)
    {
        var (host, client, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();

        var upload = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, metadata: metadata)), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("\"metadata\"", upload.GetRawText(), StringComparison.Ordinal);

        using var body = new StringContent($$"""{"metadata":{{metadata}}}""", Encoding.UTF8, "application/json");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Patch, $"photos/files/{id}", key, project, content: body), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        await ProblemAsync(await client.SendAsync(UploadTestSupport.Create(key, project, 10, UploadTestSupport.Metadata(("filename", "a"), ("metadata", metadata))), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
    }

    [Fact]
    public async Task A_replace_takes_only_the_file_part_and_checks_the_limits_again()
    {
        var (host, client, _, project, key) = await StartAsync(new { name = "photos", max_file_size = 100, allowed_mime_types = PngOnly });
        await using var _h = host;
        using var _c = client;
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();

        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, $"photos/files/{id}/content", key, project, content: Form(Png, name: "x")), Cancel),
            HttpStatusCode.BadRequest, "storage.upload_invalid");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, $"photos/files/{id}/content", key, project, content: Form(new byte[101], "x.bin", "image/png")), Cancel),
            HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, $"photos/files/{id}/content", key, project, content: Form([1, 2], "x.txt", "text/plain")), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");
        Assert.Single(host.Blobs());
        Assert.Empty(host.Staged());
    }
}
