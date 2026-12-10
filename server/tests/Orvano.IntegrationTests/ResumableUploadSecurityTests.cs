using System.Net;
using System.Net.Http.Headers;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UploadTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Resumable uploads under attack (spec 0045, the Beta list): an upload belongs to the caller that made it, one writer at a
/// time, a dropped connection keeps what arrived, hostile IDs and names never reach the disk, and rules count on every chunk.
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ResumableUploadSecurityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerOnly = new { name = "photos", rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } };

    private static readonly int[] Refusals = [409, 423];

    private static readonly HttpMethod[] Touches = [HttpMethod.Head, HttpMethod.Patch, HttpMethod.Delete, HttpMethod.Get];

    private static HttpRequestMessage Touch(HttpMethod method, string location, string? bearer, string project) =>
        method == HttpMethod.Patch ? Append(location, bearer, project, 0, Bytes(10)) : On(method, location, bearer, project);

    private static async Task ExpectNotFoundAsync(HttpClient client, string location, string? bearer, string project, string who)
    {
        foreach (var method in Touches)
        {
            using var response = await client.SendAsync(Touch(method, location, bearer, project), Cancel);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} as {who}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
            if (method != HttpMethod.Head)
            {
                await ProblemAsync(response, HttpStatusCode.NotFound, "storage.upload_not_found");
            }
        }
    }

    [Fact]
    public async Task Another_key_user_agent_or_project_cannot_see_continue_read_or_cancel_an_upload()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var (_, otherKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite, "admin"]);
        var (elsewhere, elsewhereKey) = await client.StorageProjectAsync(admin, OwnerOnly, name: "Elsewhere");
        var ada = await client.SignedInUserAsync(key, project, Cancel);
        var bob = await client.SignedInUserAsync(key, project, Cancel);

        // A key's upload: no other key, user or agent (even one with admin) may touch it.
        var (keyUpload, _) = await client.CreateUploadAsync(key, project, 1000);
        await ExpectNotFoundAsync(client, keyUpload, otherKey, project, "another key");
        await ExpectNotFoundAsync(client, keyUpload, ada.AccessToken, project, "a user");
        await ExpectNotFoundAsync(client, keyUpload, agent, project, "an agent");
        await ExpectNotFoundAsync(client, keyUpload, boss, project, "an agent with admin");
        await ExpectNotFoundAsync(client, keyUpload, elsewhereKey, elsewhere, "a key of another project");

        // A user's upload: not the other user, not the project's own server key, not an agent.
        var (adaUpload, _) = await client.CreateUploadAsync(ada.AccessToken, project, 1000);
        await ExpectNotFoundAsync(client, adaUpload, bob.AccessToken, project, "another user");
        await ExpectNotFoundAsync(client, adaUpload, key, project, "the server key");
        await ExpectNotFoundAsync(client, adaUpload, boss, project, "an agent with admin");

        // A key of another project naming this project is refused before it reaches the upload.
        using (var crossed = await client.SendAsync(On(HttpMethod.Head, adaUpload, elsewhereKey, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, crossed.StatusCode);
        }

        // Nothing those calls did moved either upload; their owners carry on.
        Assert.Equal(0, await client.OffsetAsync(keyUpload, key, project));
        Assert.Equal(0, await client.OffsetAsync(adaUpload, ada.AccessToken, project));
        var bytes = Bytes(1000);
        using var done = await client.SendAllAsync(adaUpload, ada.AccessToken, project, bytes, 1000);
        var fileId = HeaderOf(done, "Orvano-File-Id")!;
        var stored = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}", ada.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(ada.UserId, stored.GetProperty("owner_id").GetString());
        using var bobRead = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}", bob.AccessToken, project), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, bobRead.StatusCode);
        using var adaRead = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}/content", ada.AccessToken, project), Cancel);
        Assert.Equal(bytes, await adaRead.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task A_guest_cannot_start_an_upload_even_on_a_bucket_open_to_anyone()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", rules = new { read = L("any"), create = L("any") } });

        var refused = await ProblemAsync(await client.SendAsync(Create(null, project, 100, Metadata(("filename", "guest.bin"))), Cancel),
            HttpStatusCode.Forbidden, "storage.permission_denied");
        Assert.Contains("guest", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A guest has no actor to match an upload against, so every touch of a key's upload is not found (found live: it was a 500).
        var (location, _) = await client.CreateUploadAsync(key, project, 100);
        await ExpectNotFoundAsync(client, location, null, project, "a guest");
        Assert.Equal(0, await client.OffsetAsync(location, key, project));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
    }

    [Fact]
    public async Task Tightened_rules_refuse_the_next_chunk_and_loosened_ones_let_it_finish()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var ada = await client.SignedInUserAsync(key, project, Cancel);
        var bytes = Bytes(1000);
        var (location, _) = await client.CreateUploadAsync(ada.AccessToken, project, bytes.Length);
        using (await client.SendAllAsync(location, ada.AccessToken, project, bytes[..400], 400))
        {
        }

        await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/photos", admin, project, new { rules = new { create = L() } }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Append(location, ada.AccessToken, project, 400, bytes[400..]), Cancel), HttpStatusCode.Forbidden, "storage.permission_denied");
        Assert.Equal(400, await client.OffsetAsync(location, ada.AccessToken, project));

        // Closing the bucket to her altogether hides it, and the upload with it.
        await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/photos", admin, project, new { rules = new { read = L(), update = L(), delete = L() } }), Cancel),
            HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Append(location, ada.AccessToken, project, 400, bytes[400..]), Cancel), HttpStatusCode.NotFound, "storage.bucket_not_found");

        await JsonAsync(await client.SendAsync(Console(HttpMethod.Patch, "/photos", admin, project,
            new { rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } }), Cancel), HttpStatusCode.OK, Cancel);
        using var done = await client.SendAllAsync(location, ada.AccessToken, project, bytes, 600, from: 400);
        Assert.StartsWith("fil_", HeaderOf(done, "Orvano-File-Id"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_writer_at_a_time_a_second_append_or_a_cancel_waits_with_423_and_a_lapsed_lease_is_taken_over()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = Bytes(1000);
        var (location, _) = await client.CreateUploadAsync(key, project, bytes.Length);

        // A chunk that is still streaming holds the lease.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Append(location, key, project, 0, []);
        slow.Content = new HeldContent(bytes[..600], 300, gate.Task);
        slow.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/offset+octet-stream");
        var first = client.SendAsync(slow, Cancel);
        await WaitUntilAsync(async () => await ScalarAsync<bool>(owner, "SELECT lease_id IS NOT NULL FROM storage.uploads", Cancel));

        using (var second = await client.SendAsync(Append(location, key, project, 0, bytes[..600]), Cancel))
        {
            Assert.NotNull(second.Headers.RetryAfter);
            await ProblemAsync(second, HttpStatusCode.Locked, "storage.upload_busy");
        }

        using (var cancel = await client.SendAsync(On(HttpMethod.Delete, location, key, project), Cancel))
        {
            await ProblemAsync(cancel, HttpStatusCode.Locked, "storage.upload_busy");
        }

        gate.SetResult();
        using (var finished = await first)
        {
            Assert.Equal(HttpStatusCode.NoContent, finished.StatusCode);
            Assert.Equal("600", HeaderOf(finished, "Upload-Offset"));
        }

        // The same chunk again is a stale offset now, not a second copy of its bytes.
        await ProblemAsync(await client.SendAsync(Append(location, key, project, 0, bytes[..600]), Cancel), HttpStatusCode.Conflict, "storage.upload_offset_mismatch");

        // A live lease left by a writer that died holds until it lapses; then the next writer takes it over.
        await ExecuteAsync(owner, "UPDATE storage.uploads SET lease_id = gen_random_uuid(), lease_until = now() + interval '1 minute'", Cancel);
        await ProblemAsync(await client.SendAsync(Append(location, key, project, 600, bytes[600..]), Cancel), HttpStatusCode.Locked, "storage.upload_busy");
        await ExecuteAsync(owner, "UPDATE storage.uploads SET lease_until = now() - interval '1 second'", Cancel);
        using var last = await client.SendAsync(Append(location, key, project, 600, bytes[600..]), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, last.StatusCode);
        var fileId = HeaderOf(last, "Orvano-File-Id")!;
        var file = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Sha256(bytes), file.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task Racing_last_chunks_make_one_file_with_one_event()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = Bytes(800);
        var (location, _) = await client.CreateUploadAsync(key, project, bytes.Length);
        using (await client.SendAllAsync(location, key, project, bytes[..400], 400))
        {
        }

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.SendAsync(Append(location, key, project, 400, bytes[400..]), Cancel)));
        var statuses = answers.Select(a => (int)a.StatusCode).Order().ToList();
        Assert.Equal(1, statuses.Count(s => s == 204));
        Assert.All(statuses.Where(s => s != 204), s => Assert.Contains(s, Refusals));
        var fileIds = answers.Select(a => HeaderOf(a, "Orvano-File-Id")).OfType<string>().Distinct().ToList();
        Assert.Single(fileIds);
        foreach (var answer in answers)
        {
            answer.Dispose();
        }

        Assert.Single(await StoragePayloadsAsync(owner, project, "storage.file.created"));
        Assert.Single(host.Files());
        Assert.Empty(host.Partials());
    }

    [Fact]
    public async Task A_connection_dropped_mid_chunk_keeps_what_arrived_and_the_upload_resumes_from_there()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = Bytes(2000);
        var (location, _) = await client.CreateUploadAsync(key, project, bytes.Length);

        // The client sends 700 bytes of a 1,200 byte chunk, waits until they are on disk, then the connection breaks.
        var cut = Append(location, key, project, 0, []);
        var partials = () => host.Partials().Select(p => new FileInfo(Path.Combine(host.StorageRoot, p)).Length).DefaultIfEmpty(0).Max();
        cut.Content = new CutContent(bytes[..700], 1200, () => WaitUntilAsync(() => Task.FromResult(partials() >= 700)));
        cut.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/offset+octet-stream");
        await Assert.ThrowsAnyAsync<Exception>(() => client.SendAsync(cut, Cancel));

        await WaitUntilAsync(async () => await ScalarAsync<bool>(owner, "SELECT lease_id IS NULL FROM storage.uploads", Cancel));
        var offset = await client.OffsetAsync(location, key, project);
        Assert.Equal(700, offset);

        using var done = await client.SendAllAsync(location, key, project, bytes, 1300, from: offset);
        var fileId = HeaderOf(done, "Orvano-File-Id")!;
        var file = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{fileId}", key, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Sha256(bytes), file.GetProperty("sha256").GetString());
        Assert.Equal(2000, file.GetProperty("size").GetInt64());
    }

    [Theory]
    [InlineData("..")]
    [InlineData("..%2F..%2Fprojects")]
    [InlineData("%2e%2e")]
    [InlineData("upl_..")]
    [InlineData("upl_%2e%2e%2f%2e%2e%2ftmp")]
    [InlineData("upl_00000000000000000000000000")]
    [InlineData("fil_01jf8k2m4q0000000000000001")]
    public async Task A_hostile_upload_id_is_not_found_and_touches_no_file(string hostile)
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var (location, _) = await client.CreateUploadAsync(key, project, 100);
        using (await client.SendAllAsync(location, key, project, Bytes(50), 50))
        {
        }

        var before = host.Blobs();
        foreach (var method in Touches)
        {
            using var response = await client.SendAsync(ContractCheck.Skip(Touch(method, $"/v1/storage/photos/uploads/{hostile}", key, project)), Cancel);
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{method} {hostile}: {(int)response.StatusCode}");
        }

        Assert.Equal(before, host.Blobs());
        Assert.Equal(50, await client.OffsetAsync(location, key, project));
    }

    [Theory]
    [InlineData("../../../etc/passwd")]
    [InlineData("a/../../b")]
    [InlineData("./x")]
    [InlineData("/abs")]
    public async Task A_traversal_name_is_refused_at_create_and_writes_nothing(string name)
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);

        await ProblemAsync(await client.SendAsync(Create(key, project, 10, Metadata(("filename", name))), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.uploads", Cancel));
        Assert.Empty(host.Blobs());
    }

    [Fact]
    public async Task An_idempotency_key_is_accepted_and_ignored_so_a_reused_key_never_replays_a_chunk()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = Bytes(600);

        var create = Create(key, project, bytes.Length, Metadata(("filename", "a.bin"))).WithHeader("Idempotency-Key", "same");
        using var created = await client.SendAsync(create, Cancel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var again = await client.SendAsync(Create(key, project, bytes.Length, Metadata(("filename", "a.bin"))).WithHeader("Idempotency-Key", "same"), Cancel);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.NotEqual(created.Headers.Location, again.Headers.Location);
        Assert.Null(HeaderOf(again, "Idempotency-Replayed"));

        var location = created.Headers.Location!.OriginalString;
        using (var one = await client.SendAsync(Append(location, key, project, 0, bytes[..300]).WithHeader("Idempotency-Key", "chunk"), Cancel))
        {
            Assert.Equal("300", HeaderOf(one, "Upload-Offset"));
        }

        using var two = await client.SendAsync(Append(location, key, project, 300, bytes[300..]).WithHeader("Idempotency-Key", "chunk"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, two.StatusCode);
        Assert.Null(HeaderOf(two, "Idempotency-Replayed"));
        Assert.StartsWith("fil_", HeaderOf(two, "Orvano-File-Id"), StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold within 15 seconds.");
            await Task.Delay(25, Cancel);
        }
    }

    /// <summary>A body that sends its first bytes, then waits for <c>gate</c> before the rest.</summary>
    private sealed class HeldContent(byte[] bytes, int before, Task gate) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, before));
            await stream.FlushAsync();
            await gate;
            await stream.WriteAsync(bytes.AsMemory(before));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    /// <summary>A body that declares <c>declared</c> bytes, sends <c>bytes</c>, waits for <c>sent</c>, then breaks.</summary>
    private sealed class CutContent(byte[] bytes, long declared, Func<Task> sent) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
            await sent();
            throw new IOException("The connection dropped.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = declared;
            return true;
        }
    }
}
