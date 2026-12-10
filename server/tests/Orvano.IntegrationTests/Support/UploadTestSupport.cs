using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the resumable upload tests (spec 0045): tus requests on the client routes and the management twins.</summary>
public static class UploadTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The <c>Upload-Metadata</c> value for the pairs given (a null value sends the key alone).</summary>
    public static string Metadata(params (string Key, string? Value)[] pairs) =>
        string.Join(',', pairs.Select(p => p.Value is null ? p.Key : $"{p.Key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Value))}"));

    /// <summary>Adds <c>Tus-Resumable: 1.0.0</c> unless <paramref name="version"/> says otherwise (null sends none).</summary>
    public static HttpRequestMessage Tus(this HttpRequestMessage request, string? version = "1.0.0")
    {
        ArgumentNullException.ThrowIfNull(request);
        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("Tus-Resumable", version);
        }

        return request;
    }

    /// <summary>A client create on <c>/v1/storage/{bucket}/uploads</c> with a bearer credential, or none for a guest.</summary>
    public static HttpRequestMessage Create(string? bearer, string project, long? length, string? metadata = null, string bucket = "photos")
    {
        var request = KeyTestSupport.WithKey(HttpMethod.Post, $"/v1/storage/{bucket}/uploads", bearer, project).Tus();
        AddCreateHeaders(request, length, metadata);
        return request;
    }

    /// <summary>A management create on <c>/v1/storage/buckets/{bucket}/uploads</c> as a console member.</summary>
    public static HttpRequestMessage CreateAsMember(TestSession session, string project, long? length, string? metadata = null, string bucket = "photos")
    {
        var request = ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/storage/buckets/{bucket}/uploads", session, project).Tus();
        AddCreateHeaders(request, length, metadata);
        return request;
    }

    private static void AddCreateHeaders(HttpRequestMessage request, long? length, string? metadata)
    {
        if (length is { } size)
        {
            request.Headers.TryAddWithoutValidation("Upload-Length", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (metadata is not null)
        {
            request.Headers.TryAddWithoutValidation("Upload-Metadata", metadata);
        }
    }

    /// <summary>An append of <paramref name="bytes"/> at <paramref name="offset"/> to the upload at <paramref name="location"/>.</summary>
    public static HttpRequestMessage Append(string location, string? bearer, string project, long offset, byte[] bytes, string contentType = "application/offset+octet-stream")
    {
        var request = KeyTestSupport.WithKey(HttpMethod.Patch, location, bearer, project).Tus();
        request.Headers.TryAddWithoutValidation("Upload-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return request;
    }

    /// <summary>A HEAD, DELETE or GET on the upload at <paramref name="location"/>.</summary>
    public static HttpRequestMessage On(HttpMethod method, string location, string? bearer, string project) =>
        method == HttpMethod.Get ? KeyTestSupport.WithKey(method, location, bearer, project) : KeyTestSupport.WithKey(method, location, bearer, project).Tus();

    /// <summary>Creates an upload and answers its <c>Location</c> path and body.</summary>
    public static async Task<(string Location, JsonElement Body)> CreateUploadAsync(this HttpClient client, string? bearer, string project, long length,
        string name = "big.bin", string? type = null, string bucket = "photos", string? metadata = null)
    {
        var pairs = new List<(string, string?)> { ("filename", name) };
        if (type is not null)
        {
            pairs.Add(("filetype", type));
        }

        if (metadata is not null)
        {
            pairs.Add(("metadata", metadata));
        }

        var response = await client.SendAsync(Create(bearer, project, length, Metadata([.. pairs]), bucket), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        Assert.Equal("1.0.0", HeaderOf(response, "Tus-Resumable"));
        return (response.Headers.Location!.OriginalString, body);
    }

    /// <summary>Sends <paramref name="bytes"/> in chunks of <paramref name="chunk"/> and answers the last response.</summary>
    public static async Task<HttpResponseMessage> SendAllAsync(this HttpClient client, string location, string? bearer, string project, byte[] bytes, int chunk, long from = 0)
    {
        HttpResponseMessage? last = null;
        for (var offset = from; offset < bytes.Length; offset += chunk)
        {
            last?.Dispose();
            var piece = bytes[(int)offset..(int)Math.Min(bytes.Length, offset + chunk)];
            last = await client.SendAsync(Append(location, bearer, project, offset, piece), Cancel);
            Assert.True(last.StatusCode == HttpStatusCode.NoContent, $"append at {offset}: {(int)last.StatusCode} {await last.Content.ReadAsStringAsync(Cancel)}");
        }

        return last!;
    }

    /// <summary>The upload's offset from HEAD.</summary>
    public static async Task<long> OffsetAsync(this HttpClient client, string location, string? bearer, string project)
    {
        using var response = await client.SendAsync(On(HttpMethod.Head, location, bearer, project), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return long.Parse(HeaderOf(response, "Upload-Offset")!, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The one value of a response header, or null.</summary>
    public static string? HeaderOf(HttpResponseMessage response, string name)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Headers.TryGetValues(name, out var values) ? values.Single() : null;
    }

    /// <summary>The partial blobs under the host's storage root.</summary>
    public static List<string> Partials(this OrvanoAppFactory host) =>
        [.. host.Blobs().Where(b => b.Contains($"{Path.DirectorySeparatorChar}uploads{Path.DirectorySeparatorChar}", StringComparison.Ordinal))];

    /// <summary>The finished file blobs (partials excluded).</summary>
    public static List<string> Files(this OrvanoAppFactory host) =>
        [.. host.Blobs().Where(b => !b.Contains($"{Path.DirectorySeparatorChar}uploads{Path.DirectorySeparatorChar}", StringComparison.Ordinal))];

    /// <summary>Random bytes that no sniffer signature matches.</summary>
    public static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        bytes[0] = (byte)'x';
        return bytes;
    }
}
