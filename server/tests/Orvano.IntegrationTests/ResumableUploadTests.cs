using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UploadTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Resumable uploads over tus (spec 0045): the thread, offsets, the tus version, limits across chunks and dry runs.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ResumableUploadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(OrvanoAppFactory Host, HttpClient Client, string Owner, TestSession Admin, string Project, string Key)> StartAsync(object? bucket = null,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, settings);
        var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, bucket);
        return (host, client, owner, admin, project, key);
    }

    [Fact]
    public async Task A_file_sent_in_chunks_becomes_one_file_with_one_event_and_one_audit_row()
    {
        var (host, client, owner, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var bytes = Bytes(2500);

        var (location, created) = await client.CreateUploadAsync(key, project, bytes.Length, "movies/big.bin", metadata: """{"kind":"clip"}""");
        Assert.StartsWith("/v1/storage/photos/uploads/upl_", location, StringComparison.Ordinal);
        Assert.Equal(0, created.GetProperty("offset").GetInt64());
        Assert.Equal(2500, created.GetProperty("length").GetInt64());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("file").ValueKind);
        Assert.Equal(0, await client.OffsetAsync(location, key, project));

        using (var first = await client.SendAsync(Append(location, key, project, 0, bytes[..1000]), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
            Assert.Equal("1000", HeaderOf(first, "Upload-Offset"));
            Assert.NotNull(HeaderOf(first, "Upload-Expires"));
            Assert.Null(HeaderOf(first, "Orvano-File-Id"));
        }

        Assert.Equal(1000, await client.OffsetAsync(location, key, project));
        Assert.Single(host.Partials());
        Assert.Empty(host.Files());

        using var last = await client.SendAllAsync(location, key, project, bytes, 1000, from: 1000);
        var fileId = HeaderOf(last, "Orvano-File-Id");
        Assert.StartsWith("fil_", fileId, StringComparison.Ordinal);
        Assert.Equal("2500", HeaderOf(last, "Upload-Offset"));

        // HEAD now reports the whole length and the file; the JSON read carries the file.
        using (var head = await client.SendAsync(On(HttpMethod.Head, location, key, project), Cancel))
        {
            Assert.Equal("2500", HeaderOf(head, "Upload-Offset"));
            Assert.Equal("2500", HeaderOf(head, "Upload-Length"));
            Assert.Equal(fileId, HeaderOf(head, "Orvano-File-Id"));
            Assert.Equal("no-store", head.Headers.CacheControl?.ToString());
        }

        var upload = await JsonAsync(await client.SendAsync(On(HttpMethod.Get, location, key, project), Cancel), HttpStatusCode.OK, Cancel);
        var file = upload.GetProperty("file");
        Assert.Equal(fileId, file.GetProperty("id").GetString());
        Assert.Equal("movies/big.bin", file.GetProperty("name").GetString());
        Assert.Equal(2500, file.GetProperty("size").GetInt64());
        Assert.Equal(Sha256(bytes), file.GetProperty("sha256").GetString());
        Assert.Equal("application/octet-stream", file.GetProperty("mime_type").GetString());
        Assert.Equal("clip", file.GetProperty("metadata").GetProperty("kind").GetString());

        using var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}/content", key, project), Cancel);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);

        Assert.Empty(host.Partials());
        Assert.Single(host.Files());
        Assert.Equal(["storage.file.created photos"], (await StorageOutboxAsync(owner, project)).Where(e => e.StartsWith("storage.", StringComparison.Ordinal)));
        Assert.Equal(["storage.file.created file"], (await StorageAuditAsync(owner, project)).Where(e => e.StartsWith("storage.", StringComparison.Ordinal)));

        // A finished upload refuses every append with its file, whatever the offset (AC-9), and cannot be cancelled.
        var again = await client.SendAsync(Append(location, key, project, 1500, bytes[1500..]), Cancel);
        Assert.Equal(fileId, HeaderOf(again, "Orvano-File-Id"));
        Assert.Equal("2500", HeaderOf(again, "Upload-Offset"));
        await ProblemAsync(again, HttpStatusCode.Conflict, "storage.upload_finished");
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Delete, location, key, project), Cancel), HttpStatusCode.Conflict, "storage.upload_finished");
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
    }

    [Fact]
    public async Task A_wrong_offset_answers_the_stored_one_and_writes_nothing()
    {
        var (host, client, _, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var bytes = Bytes(3000);
        var (location, _) = await client.CreateUploadAsync(key, project, bytes.Length);
        using (await client.SendAllAsync(location, key, project, bytes[..1000], 1000))
        {
        }

        foreach (var offset in new long[] { 0, 999, 1001, 5000 })
        {
            var wrong = await client.SendAsync(Append(location, key, project, offset, bytes[..10]), Cancel);
            Assert.Equal("1000", HeaderOf(wrong, "Upload-Offset"));
            await ProblemAsync(wrong, HttpStatusCode.Conflict, "storage.upload_offset_mismatch");
        }

        Assert.Equal(1000, await client.OffsetAsync(location, key, project));
        var bad = await ProblemAsync(await client.SendAsync(Append(location, key, project, 1000, bytes[..10]).WithHeader("Upload-Offset", "-1"), Cancel),
            HttpStatusCode.BadRequest, "storage.upload_invalid");
        Assert.Contains("Upload-Offset", bad.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(1000, await client.OffsetAsync(location, key, project));
    }

    [Fact]
    public async Task Requests_without_tus_1_0_0_or_with_the_wrong_chunk_type_are_refused()
    {
        var (host, client, _, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        foreach (var version in new string?[] { null, "0.2.2", "1.0.1" })
        {
            var request = KeyTestSupport.WithKey(HttpMethod.Post, "/v1/storage/photos/uploads", key, project).Tus(version);
            request.Headers.TryAddWithoutValidation("Upload-Length", "10");
            var refused = await client.SendAsync(request, Cancel);
            Assert.Equal("1.0.0", HeaderOf(refused, "Tus-Version"));
            Assert.Equal("1.0.0", HeaderOf(refused, "Tus-Resumable"));
            await ProblemAsync(refused, HttpStatusCode.PreconditionFailed, "storage.tus_version_unsupported");
        }

        var (location, _) = await client.CreateUploadAsync(key, project, 10);
        await ProblemAsync(await client.SendAsync(Append(location, key, project, 0, Bytes(10), "application/octet-stream"), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.upload_media_type");
        var unversioned = On(HttpMethod.Head, location, key, project);
        unversioned.Headers.Remove("Tus-Resumable");
        var head = await client.SendAsync(unversioned, Cancel);
        Assert.Equal(HttpStatusCode.PreconditionFailed, head.StatusCode);
        Assert.Equal("1.0.0", HeaderOf(head, "Tus-Version"));
        Assert.Equal(0, await client.OffsetAsync(location, key, project));
    }

    [Theory]
    [InlineData(null, "Upload-Length")]
    [InlineData("-5", "Upload-Length")]
    [InlineData("007", "Upload-Length")]
    [InlineData("12345678901234567890", "Upload-Length")]
    public async Task A_bad_upload_length_is_refused(string? length, string named)
    {
        var (host, client, _, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var request = KeyTestSupport.WithKey(HttpMethod.Post, "/v1/storage/photos/uploads", key, project).Tus();
        if (length is not null)
        {
            request.Headers.TryAddWithoutValidation("Upload-Length", length);
        }

        // Off contract on purpose: the contract's pattern refuses these lengths too.
        var problem = await ProblemAsync(await client.SendAsync(ContractCheck.Skip(request), Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");
        Assert.Contains(named, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(host.Blobs());
    }

    [Fact]
    public async Task Bad_metadata_and_a_deferred_length_are_refused_and_write_nothing()
    {
        var (host, client, owner, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        await ProblemAsync(await client.SendAsync(Create(key, project, 10, "filename !!!"), Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");
        await ProblemAsync(await client.SendAsync(Create(key, project, 10, Metadata(("filename", "a"), ("filename", "b"))), Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");
        var named = await ProblemAsync(await client.SendAsync(Create(key, project, 10, Metadata(("filename", "../etc/passwd"))), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        Assert.Equal("header", named.GetProperty("errors")[0].GetProperty("in").GetString());
        await ProblemAsync(await client.SendAsync(Create(key, project, 10, Metadata(("filename", "a"), ("metadata", "[1]"))), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Create(key, project, 10, Metadata(("filename", "a"), ("owner_id", "nope"))), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");

        var deferred = KeyTestSupport.WithKey(HttpMethod.Post, "/v1/storage/photos/uploads", key, project).Tus();
        deferred.Headers.TryAddWithoutValidation("Upload-Defer-Length", "1");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(deferred), Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");

        Assert.Empty(await TenancyTestHelpers.ColumnAsync(owner, "SELECT id::text FROM storage.uploads", Cancel));
    }

    [Fact]
    public async Task A_zero_length_upload_is_a_file_at_once()
    {
        var (host, client, owner, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var response = await client.SendAsync(Create(key, project, 0, Metadata(("filename", "empty.txt"))), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var fileId = HeaderOf(response, "Orvano-File-Id");
        Assert.Equal(fileId, body.GetProperty("file").GetProperty("id").GetString());
        Assert.Equal(Sha256([]), body.GetProperty("file").GetProperty("sha256").GetString());
        Assert.Equal(0, body.GetProperty("file").GetProperty("size").GetInt64());
        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
        Assert.Empty(host.Partials());
        Assert.Single(host.Files());
    }

    [Fact]
    public async Task Size_limits_hold_on_the_declared_length_on_each_chunk_and_when_the_bucket_shrinks()
    {
        var (host, client, owner, admin, project, key) = await StartAsync(new { name = "photos", max_file_size = 2000 });
        await using var _h = host;
        using var _c = client;

        var over = await ProblemAsync(await client.SendAsync(Create(key, project, 2001, Metadata(("filename", "a.bin"))), Cancel), HttpStatusCode.RequestEntityTooLarge,
            "storage.file_too_large");
        Assert.Contains("max_file_size", over.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A chunk longer than the bytes still missing is refused before a byte is read, and nothing moves.
        var (location, _) = await client.CreateUploadAsync(key, project, 1500);
        using (await client.SendAllAsync(location, key, project, Bytes(500), 500))
        {
        }

        await ProblemAsync(await client.SendAsync(Append(location, key, project, 500, Bytes(1001)), Cancel), HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        Assert.Equal(500, await client.OffsetAsync(location, key, project));

        // The bucket's limit drops below the declared length: the next append ends the upload and its bytes.
        using (var shrink = await client.SendAsync(Console(HttpMethod.Patch, "/photos", admin, project, new { max_file_size = 1000 }), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, shrink.StatusCode);
        }

        await ProblemAsync(await client.SendAsync(Append(location, key, project, 500, Bytes(500)), Cancel), HttpStatusCode.RequestEntityTooLarge, "storage.file_too_large");
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, location, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        Assert.Empty(host.Partials());
        Assert.Empty(await StoragePayloadsAsync(owner, project, "storage.file.created"));
    }

    [Fact]
    public async Task The_allow_list_holds_on_the_declared_type_and_on_the_bytes()
    {
        var pngOnly = new { name = "photos", allowed_mime_types = new[] { "image/png" } };
        var (host, client, owner, _, project, key) = await StartAsync(pngOnly);
        await using var _h = host;
        using var _c = client;

        await ProblemAsync(await client.SendAsync(Create(key, project, 600, Metadata(("filename", "a.txt"), ("filetype", "text/plain"))), Cancel),
            HttpStatusCode.UnsupportedMediaType, "storage.mime_type_not_allowed");

        // Declared as a PNG, but the first 512 bytes are a PDF: refused once they all arrived, and the upload is gone.
        var pdf = Bytes(600);
        "%PDF-1.7\n"u8.ToArray().CopyTo(pdf, 0);
        var (fake, _) = await client.CreateUploadAsync(key, project, 1200, "fake.png", "image/png");
        using (await client.SendAllAsync(fake, key, project, pdf[..300], 300))
        {
        }

        Assert.Equal(300, await client.OffsetAsync(fake, key, project));
        var sniffed = await ProblemAsync(await client.SendAsync(Append(fake, key, project, 300, pdf[300..]), Cancel), HttpStatusCode.UnsupportedMediaType,
            "storage.mime_type_not_allowed");
        Assert.Contains("application/pdf", sniffed.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, fake, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        Assert.Empty(host.Partials());

        // A real PNG passes, in chunks smaller than the sniff length.
        var png = new byte[1200];
        Png.CopyTo(png, 0);
        var (real, _) = await client.CreateUploadAsync(key, project, png.Length, "real.png");
        using var last = await client.SendAllAsync(real, key, project, png, 100);
        var file = Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
        Assert.Equal("image/png", file.GetProperty("file").GetProperty("mime_type").GetString());
        Assert.Equal(HeaderOf(last, "Orvano-File-Id"), file.GetProperty("file").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Dry_runs_check_everything_and_change_nothing()
    {
        var (host, client, owner, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;

        var dry = Create(key, project, 100, Metadata(("filename", "a.bin")));
        dry.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        var result = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, result.GetProperty("status").GetInt32());
        Assert.Empty(await TenancyTestHelpers.ColumnAsync(owner, "SELECT id::text FROM storage.uploads", Cancel));

        var (location, _) = await client.CreateUploadAsync(key, project, 100);
        var append = Append(location, key, project, 0, Bytes(40));
        append.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        var appended = await client.SendAsync(append, Cancel);
        var body = await JsonAsync(appended, HttpStatusCode.OK, Cancel);
        Assert.Equal(204, body.GetProperty("status").GetInt32());
        Assert.Equal("40", HeaderOf(appended, "Upload-Offset"));
        Assert.Equal(0, await client.OffsetAsync(location, key, project));

        var cancel = On(HttpMethod.Delete, location, key, project);
        cancel.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        Assert.Equal(204, (await JsonAsync(await client.SendAsync(cancel, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("status").GetInt32());
        Assert.Equal(0, await client.OffsetAsync(location, key, project));
        Assert.DoesNotContain(await StorageOutboxAsync(owner, project), e => e.StartsWith("storage.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_deletes_the_upload_and_queues_its_bytes()
    {
        var (host, client, owner, _, project, key) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var (location, _) = await client.CreateUploadAsync(key, project, 100);
        using (await client.SendAllAsync(location, key, project, Bytes(50), 50))
        {
        }

        using (var cancelled = await client.SendAsync(On(HttpMethod.Delete, location, key, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
            Assert.Equal("1.0.0", HeaderOf(cancelled, "Tus-Resumable"));
        }

        await ProblemAsync(await client.SendAsync(On(HttpMethod.Head, location, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        await ProblemAsync(await client.SendAsync(On(HttpMethod.Delete, location, key, project), Cancel), HttpStatusCode.NotFound, "storage.upload_not_found");
        var queued = await TenancyTestHelpers.ColumnAsync(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'storage.delete_blobs'", Cancel);
        Assert.Contains(queued, p => p.Contains("upload_ids", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_caps_on_open_uploads_hold()
    {
        var (host, client, _, admin, project, key) = await StartAsync(new { name = "photos", max_file_size = 2147483648L }, new Dictionary<string, string>
        {
            ["Storage:MaxFileSize"] = "2147483648",
            ["Storage:Uploads:MaxPerCaller"] = "2",
            ["Storage:Uploads:MaxPendingBytesPerProject"] = "1073741824",
        });
        await using var _h = host;
        using var _c = client;

        await client.CreateUploadAsync(key, project, 100);
        var (second, _) = await client.CreateUploadAsync(key, project, 100);
        var capped = await ProblemAsync(await client.SendAsync(Create(key, project, 100, Metadata(("filename", "c"))), Cancel), HttpStatusCode.Conflict,
            "storage.upload_limit_reached");
        Assert.Contains("MaxPerCaller", capped.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A cancelled upload no longer counts; another caller has its own count but shares the project's bytes.
        using (await client.SendAsync(On(HttpMethod.Delete, second, key, project), Cancel))
        {
        }

        await client.CreateUploadAsync(key, project, 100);
        const long Left = 1073741824 - 200;
        var bytes = await ProblemAsync(await client.SendAsync(CreateAsMember(admin, project, Left + 1, Metadata(("filename", "d"))), Cancel), HttpStatusCode.Conflict,
            "storage.upload_limit_reached");
        Assert.Contains("MaxPendingBytesPerProject", bytes.GetProperty("detail").GetString(), StringComparison.Ordinal);
        using var fits = await client.SendAsync(CreateAsMember(admin, project, Left, Metadata(("filename", "d"))), Cancel);
        Assert.Equal(HttpStatusCode.Created, fits.StatusCode);
    }

    [Fact]
    public async Task The_management_twins_upload_as_a_member()
    {
        var (host, client, owner, admin, project, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var bytes = Bytes(300);

        var created = await client.SendAsync(CreateAsMember(admin, project, bytes.Length, Metadata(("filename", "console.bin"))), Cancel);
        await JsonAsync(created, HttpStatusCode.Created, Cancel);
        var location = created.Headers.Location!.OriginalString;
        Assert.StartsWith("/v1/storage/buckets/photos/uploads/upl_", location, StringComparison.Ordinal);

        var append = ProjectTestSupport.InProject(HttpMethod.Patch, location, admin, project).Tus();
        append.Headers.TryAddWithoutValidation("Upload-Offset", "0");
        append.Content = new ByteArrayContent(bytes);
        append.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
        using var done = await client.SendAsync(append, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        var fileId = HeaderOf(done, "Orvano-File-Id");

        var upload = await JsonAsync(await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, location, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(fileId, upload.GetProperty("file").GetProperty("id").GetString());
        Assert.Equal(["storage.file.created file"], (await StorageAuditAsync(owner, project)).Where(e => e.StartsWith("storage.", StringComparison.Ordinal)));
    }
}

internal static class UploadRequestExtensions
{
    public static HttpRequestMessage WithHeader(this HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }
}
