using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The file thread of spec 0041 (AC-7, AC-11 to AC-14, AC-17): upload, read, list, download, change, replace and delete.</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageFileTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_uploads_reads_lists_downloads_changes_replaces_and_deletes_a_file()
    {
        var (host, owner, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var user = await client.CreateUserIdAsync(key, project, Cancel);

        var response = await client.SendAsync(Files(HttpMethod.Post, "photos/files", key, project,
            content: Form(Png, "cat.png", "image/png", name: "pets/cat.png", metadata: """{"alt":"a cat"}""", ownerId: user)), Cancel);
        var file = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = file.GetProperty("id").GetString()!;
        Assert.StartsWith("fil_", id, StringComparison.Ordinal);
        Assert.Equal($"/v1/storage/photos/files/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("photos", file.GetProperty("bucket").GetString());
        Assert.Equal("pets/cat.png", file.GetProperty("name").GetString());
        Assert.Equal(Png.Length, file.GetProperty("size").GetInt64());
        Assert.Equal("image/png", file.GetProperty("mime_type").GetString());
        Assert.Equal(Sha256(Png), file.GetProperty("sha256").GetString());
        Assert.Equal(user, file.GetProperty("owner_id").GetString());
        Assert.Equal("""{"alt":"a cat"}""", file.GetProperty("metadata").GetRawText());
        var blob = Assert.Single(host.Blobs());
        Assert.StartsWith(Path.Combine("projects", project), blob, StringComparison.Ordinal);
        // The key is built from typed IDs only (BlobKey), never the name: a check for "cat" alone also matched a random
        // project ID now and then, so match the whole key shape instead.
        Assert.Matches("^projects/prj_[0-9a-z]{26}/bkt_[0-9a-z]{26}/[0-9a-f]{2}/[0-9a-f]{32}$", blob.Replace('\\', '/'));
        Assert.Empty(host.Staged());

        var read = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(file.GetRawText(), read.GetRawText());

        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Png, await download.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal("image/png", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment; filename=\"cat.png\"; filename*=UTF-8''cat.png", Assert.Single(download.Content.Headers.GetValues("Content-Disposition")));
        Assert.Equal($"\"{Sha256(Png)}\"", download.Headers.ETag?.ToString());

        // The management twin answers the same file.
        var twin = await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, $"/photos/files/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, twin.GetProperty("id").GetString());

        var changed = await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"photos/files/{id}", key, project, new { name = "pets/kitten.png", metadata = (object?)null, owner_id = (string?)null }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("pets/kitten.png", changed.GetProperty("name").GetString());
        Assert.Equal("{}", changed.GetProperty("metadata").GetRawText());
        Assert.Equal(JsonValueKind.Null, changed.GetProperty("owner_id").ValueKind);

        var text = Encoding.UTF8.GetBytes("not a picture any more");
        var replaced = await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"photos/files/{id}/content", key, project, content: Form(text, "x.txt", "text/plain")), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(id, replaced.GetProperty("id").GetString());
        Assert.Equal("pets/kitten.png", replaced.GetProperty("name").GetString());
        Assert.Equal("text/plain", replaced.GetProperty("mime_type").GetString());
        Assert.Equal(Sha256(text), replaced.GetProperty("sha256").GetString());
        Assert.Equal(2, host.Blobs().Count);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(host.Blobs());
        Assert.Equal(text, await (await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel)).Content.ReadAsByteArrayAsync(Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"photos/files/{id}", key, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}", key, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(host.Blobs());

        Assert.Equal(["bucket.created -", "storage.file.created photos", "storage.file.updated photos", "storage.file.updated photos", "storage.file.deleted photos"],
            await StorageOutboxAsync(owner, project));
        Assert.Equal(["bucket.created bucket", "storage.file.created file", "storage.file.updated file", "storage.file.updated file", "storage.file.deleted file"],
            await StorageAuditAsync(owner, project));
        var created = Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(file.GetRawText()), System.Text.Json.Nodes.JsonNode.Parse(created.GetProperty("file").GetRawText())));
        var updates = await StoragePayloadsAsync(owner, project, "storage.file.updated");
        Assert.False(updates[0].GetProperty("content_replaced").GetBoolean());
        Assert.Equal(user, updates[0].GetProperty("old_owner_id").GetString());
        Assert.True(updates[1].GetProperty("content_replaced").GetBoolean());
    }

    [Theory]
    [InlineData("page.html", "text/html", "<html><script>alert(1)</script></html>")]
    [InlineData("logo.svg", "image/svg+xml", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    public async Task Html_and_svg_come_back_as_attachments_under_the_sandbox_csp(string fileName, string type, string body)
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Encoding.UTF8.GetBytes(body), fileName, type)).GetProperty("id").GetString();

        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(type, download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox; frame-ancestors 'none'", Assert.Single(download.Headers.GetValues("Content-Security-Policy")));
        Assert.True(download.Headers.CacheControl is { Private: true, NoCache: true, MaxAge: null }, download.Headers.CacheControl?.ToString());
        Assert.NotNull(download.Content.Headers.LastModified);
    }

    [Theory]
    [InlineData("résumé \"final\";%.pdf", "r_sum_ _final___.pdf", "r%C3%A9sum%C3%A9%20%22final%22%3B%25.pdf")]
    [InlineData("folder/日本.txt", "__.txt", "%E6%97%A5%E6%9C%AC.txt")]
    [InlineData("a😀b", "a_b", "a%F0%9F%98%80b")]
    public async Task The_file_name_header_is_ascii_with_an_rfc_5987_twin(string name, string ascii, string encoded)
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, [1, 2, 3], "x.bin", "application/octet-stream", name: name)).GetProperty("id").GetString();

        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel);
        Assert.Equal($"attachment; filename=\"{ascii}\"; filename*=UTF-8''{encoded}", Assert.Single(download.Content.Headers.GetValues("Content-Disposition")));
    }

    [Fact]
    public async Task Range_and_if_none_match_answer_206_416_and_304()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = Encoding.ASCII.GetBytes("0123456789");
        var id = (await client.UploadAsync(key, project, bytes, "digits.txt", "text/plain")).GetProperty("id").GetString();

        var ranged = Files(HttpMethod.Get, $"photos/files/{id}/content", key, project);
        ranged.Headers.Range = new RangeHeaderValue(2, 4);
        var partial = await client.SendAsync(ranged, Cancel);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("234", await partial.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("bytes 2-4/10", partial.Content.Headers.ContentRange?.ToString());
        AssertGuarded(partial, "digits.txt");

        var beyond = Files(HttpMethod.Get, $"photos/files/{id}/content", key, project);
        beyond.Headers.Range = new RangeHeaderValue(50, 60);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, (await client.SendAsync(beyond, Cancel)).StatusCode);

        var cached = Files(HttpMethod.Get, $"photos/files/{id}/content", key, project);
        cached.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{Sha256(bytes)}\""));
        var notModified = await client.SendAsync(cached, Cancel);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal("nosniff", Assert.Single(notModified.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(DownloadCsp, Assert.Single(notModified.Headers.GetValues("Content-Security-Policy")));
    }

    private const string DownloadCsp = "default-src 'none'; sandbox; frame-ancestors 'none'";

    // Spec 0041, AC-11: a partial answer carries the same guards as a whole one, so a range cannot dodge them.
    private static void AssertGuarded(HttpResponseMessage response, string fileName)
    {
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(fileName, response.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(DownloadCsp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
    }

    [Fact]
    public async Task The_list_pages_by_name_bytewise_and_matches_a_prefix_literally()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        foreach (var name in new[] { "b/2", "a%/1", "B", "a_/1", "b/1", "ab" })
        {
            await client.UploadAsync(key, project, [1], "x", "text/plain", name: name);
        }

        async Task<List<string>> NamesAsync(string query) =>
            [.. (await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files" + query, key, project), Cancel), HttpStatusCode.OK, Cancel))
                .GetProperty("data").EnumerateArray().Select(f => f.GetProperty("name").GetString()!)];

        Assert.Equal(["B", "a%/1", "a_/1", "ab", "b/1", "b/2"], await NamesAsync(""));
        Assert.Equal(["b/1", "b/2"], await NamesAsync("?prefix=b%2F"));
        Assert.Equal(["a%/1"], await NamesAsync("?prefix=a%25"));
        Assert.Equal(["a_/1"], await NamesAsync("?prefix=a_"));

        var first = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files?limit=4", key, project), Cancel), HttpStatusCode.OK, Cancel);
        var cursor = first.GetProperty("next_cursor").GetString();
        Assert.Equal(["b/1", "b/2"], await NamesAsync($"?limit=4&cursor={Uri.EscapeDataString(cursor!)}"));
    }

    [Fact]
    public async Task A_file_of_another_bucket_or_a_malformed_id_is_not_found()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "docs" });
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();

        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"docs/files/{id}", key, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files/fil_nope", key, project), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "nothing/files", key, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
    }

    [Fact]
    public async Task Users_guests_and_agents_without_admin_see_no_bucket_and_an_admin_agent_does()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", @public = true });
        var id = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["storage.read", "storage.write"]);
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["admin", "storage.read"]);

        foreach (var bearer in new[] { user.AccessToken, null, reader })
        {
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files", bearer, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", bearer, project), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Post, "photos/files", bearer, project, content: Form(Png)), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");
        }

        var listed = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files", adminAgent, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Single(listed.GetProperty("data").EnumerateArray());

        // A key without the storage scopes is refused before any lookup.
        var (_, plain) = await client.CreateKeyAsync(admin, project, Cancel, [Wire.Api.ApiScopes.DatabaseRead]);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, "photos/files", plain, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
    }

    [Fact]
    public async Task A_dry_run_upload_streams_and_answers_but_leaves_disk_and_database_as_they_were()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);

        var request = Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png));
        request.Headers.Add("Orvano-Dry-Run", "true");
        var answer = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, answer.GetProperty("status").GetInt32());
        Assert.Equal("image/png", answer.GetProperty("result").GetProperty("mime_type").GetString());
        var recorded = Assert.Single(answer.GetProperty("effects").GetProperty("files").EnumerateArray());
        Assert.Equal("create", recorded.GetProperty("change").GetString());
        Assert.StartsWith($"projects/{project}/", recorded.GetProperty("path").GetString(), StringComparison.Ordinal);

        Assert.Empty(host.Blobs());
        Assert.Empty(host.Staged());
        Assert.Equal(["bucket.created -"], await StorageOutboxAsync(owner, project));
    }

    [Fact]
    public async Task An_idempotent_upload_replays_and_an_upload_without_a_length_is_refused()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);

        HttpRequestMessage Keyed()
        {
            var request = Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png));
            request.Headers.Add("Idempotency-Key", "upload-1");
            return request;
        }

        var first = await JsonAsync(await client.SendAsync(Keyed(), Cancel), HttpStatusCode.Created, Cancel);
        var again = await client.SendAsync(Keyed(), Cancel);
        Assert.Equal("true", Assert.Single(again.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(first.GetRawText(), (await JsonAsync(again, HttpStatusCode.Created, Cancel)).GetRawText());
        Assert.Single(host.Blobs());
        Assert.Equal(["bucket.created -", "storage.file.created photos"], await StorageOutboxAsync(owner, project));

        var chunked = Files(HttpMethod.Post, "photos/files", key, project, content: new ChunkedContent(Form(Png)));
        chunked.Headers.Add("Idempotency-Key", "upload-2");
        await ProblemAsync(await client.SendAsync(chunked, Cancel), HttpStatusCode.BadRequest, "storage.upload_invalid");
    }
}

/// <summary>Sends another content's bytes with no <c>Content-Length</c>, so the body goes chunked.</summary>
internal sealed class ChunkedContent : HttpContent
{
    private readonly HttpContent _inner;

    public ChunkedContent(HttpContent inner)
    {
        _inner = inner;
        Headers.ContentType = inner.Headers.ContentType;
    }

    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => _inner.CopyToAsync(stream);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
