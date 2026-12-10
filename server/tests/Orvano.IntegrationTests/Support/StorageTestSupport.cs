using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the buckets and files tests (spec 0041).</summary>
public static class StorageTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The PNG signature and a little more: enough for the sniffer to call it <c>image/png</c>.</summary>
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    /// <summary>A project with a bucket <c>photos</c> and a server key holding <c>storage.read</c>, <c>storage.write</c> and the auth scopes.</summary>
    public static async Task<(string Project, string Key)> StorageProjectAsync(this HttpClient client, TestSession admin, object? bucket = null, string name = "Photos")
    {
        var project = await client.CreateProjectIdAsync(admin, name, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel,
            [ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        await client.CreateBucketAsync(admin, project, bucket ?? new { name = "photos" });
        return (project, key);
    }

    /// <summary>Creates a bucket as <paramref name="admin"/> and answers it.</summary>
    public static async Task<JsonElement> CreateBucketAsync(this HttpClient client, TestSession admin, string project, object body) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets", admin, project, body), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>A multipart upload body: the file part first, then any text parts.</summary>
    public static MultipartFormDataContent Form(byte[] bytes, string fileName = "cat.png", string? contentType = "image/png", string? name = null, string? metadata = null, string? ownerId = null)
    {
        var form = new MultipartFormDataContent("orvano-test-boundary");
        var file = new ByteArrayContent(bytes);
        if (contentType is not null)
        {
            // Without validation, so a test can send a malformed type.
            file.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        form.Add(file, "file", fileName);
        if (name is not null)
        {
            form.Add(new StringContent(name, Encoding.UTF8), "name");
        }

        if (metadata is not null)
        {
            form.Add(new StringContent(metadata, Encoding.UTF8, "application/json"), "metadata");
        }

        if (ownerId is not null)
        {
            form.Add(new StringContent(ownerId, Encoding.UTF8), "owner_id");
        }

        return form;
    }

    /// <summary>A client file request (<c>/v1/storage/{bucket}/...</c>) with a bearer credential (a key, a user or an agent token), or none for a guest.</summary>
    public static HttpRequestMessage Files(HttpMethod method, string path, string? bearer, string project, object? json = null, HttpContent? content = null)
    {
        var request = KeyTestSupport.WithKey(method, "/v1/storage/" + path, bearer, project, json);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    /// <summary>A console request on the management twins (<c>/v1/storage/buckets/...</c>).</summary>
    public static HttpRequestMessage Console(HttpMethod method, string path, TestSession session, string project, object? json = null, HttpContent? content = null)
    {
        var request = InProject(method, "/v1/storage/buckets" + path, session, project, json);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    /// <summary>Uploads a file with a key and answers its body.</summary>
    public static async Task<JsonElement> UploadAsync(this HttpClient client, string key, string project, byte[] bytes, string fileName = "cat.png", string? contentType = "image/png",
        string? name = null, string? metadata = null, string? ownerId = null, string bucket = "photos") =>
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"{bucket}/files", key, project, content: Form(bytes, fileName, contentType, name, metadata, ownerId)), Cancel),
            HttpStatusCode.Created, Cancel);

    /// <summary>Signs a link to a file with a bearer credential (spec 0043) and answers the URL.</summary>
    public static async Task<string> SignUrlAsync(this HttpClient client, string? bearer, string project, string bucket, string fileId, long? expiresIn = null)
    {
        var query = expiresIn is { } seconds ? $"?expires_in={seconds}" : "";
        var body = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"{bucket}/files/{fileId}/url{query}", bearer, project), Cancel), HttpStatusCode.OK, Cancel);
        return body.GetProperty("url").GetString()!;
    }

    /// <summary>The path and query of a link, to send to the in memory host.</summary>
    public static string PathOf(string url) => new Uri(url).PathAndQuery;

    /// <summary>The storage events of a project as <c>type resource</c>, in order.</summary>
    public static Task<List<string>> StorageOutboxAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT type || ' ' || coalesce(resource, '-') FROM core.outbox_events WHERE project_id = $1 AND (type LIKE 'storage.%' OR type LIKE 'bucket.%') ORDER BY seq",
            Cancel, Wire.Ids.ProjectId.Parse(project, null).Value);

    /// <summary>The storage audit rows of a project as <c>action target_type</c>, in time order.</summary>
    public static Task<List<string>> StorageAuditAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT action || ' ' || target_type FROM core.audit_events WHERE project_id = $1 AND (action LIKE 'storage.%' OR action LIKE 'bucket.%') ORDER BY occurred_at, id",
            Cancel, Wire.Ids.ProjectId.Parse(project, null).Value);

    /// <summary>The payloads of a project's events of one type, in order.</summary>
    public static async Task<List<JsonElement>> StoragePayloadsAsync(string owner, string project, string type) =>
        [.. (await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1 AND type = $2 ORDER BY seq",
            Cancel, Wire.Ids.ProjectId.Parse(project, null).Value, type)).Select(text => JsonDocument.Parse(text).RootElement.Clone())];

    /// <summary>
    /// Every blob under the host's store, as keys relative to the root: the files under <c>projects/</c> on disk (upload
    /// parts included, staged files excluded), or on S3 (spec 0047) the bucket's objects under <c>projects/</c> plus the
    /// upload parts, which stay on disk.
    /// </summary>
    public static List<string> Blobs(this OrvanoAppFactory host)
    {
        if (host.S3Bucket is { } bucket)
        {
            var objects = S3TestServer.KeysAsync(bucket, "projects/").GetAwaiter().GetResult();
            return [.. objects.Concat(LocalBlobs(host)).Distinct().Order(StringComparer.Ordinal)];
        }

        return LocalBlobs(host);
    }

    /// <summary>Every file under the host's local <c>projects/</c> folder, as paths relative to the root.</summary>
    public static List<string> LocalBlobs(this OrvanoAppFactory host)
    {
        var projects = Path.Combine(host.StorageRoot, "projects");
        return Directory.Exists(projects)
            ? [.. Directory.EnumerateFiles(projects, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(host.StorageRoot, f)).Order(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>
    /// Writes a blob behind Orvano's back at <paramref name="key"/> (a path relative to the root with <c>/</c>): in the
    /// host's S3 bucket on S3 (spec 0047), else on disk. For orphans and strays the sweep should find.
    /// </summary>
    public static async Task PlantAsync(this OrvanoAppFactory host, string key, byte[] bytes)
    {
        if (host.S3Bucket is { } bucket)
        {
            await S3TestServer.WriteAsync(bucket, key, bytes);
            return;
        }

        var path = Path.Combine(host.StorageRoot, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
    }

    /// <summary>Whether the host's store holds a blob at <paramref name="key"/> (S3 or disk, as <see cref="PlantAsync"/>).</summary>
    public static bool Holds(this OrvanoAppFactory host, string key) =>
        host.S3Bucket is { } bucket
            ? S3TestServer.ReadAsync(bucket, key).GetAwaiter().GetResult() is not null
            : File.Exists(Path.Combine(host.StorageRoot, key.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>The staged files under <c>tmp/</c>.</summary>
    public static List<string> Staged(this OrvanoAppFactory host)
    {
        var tmp = Path.Combine(host.StorageRoot, "tmp");
        return Directory.Exists(tmp) ? [.. Directory.EnumerateFiles(tmp).Select(Path.GetFileName).OfType<string>()] : [];
    }

    /// <summary>The lowercase hex SHA-256 of <paramref name="bytes"/>.</summary>
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
}
