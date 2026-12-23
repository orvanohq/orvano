using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Ids;
using SkiaSharp;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ImageTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Image transforms on downloads and links, their headers and their cache (spec 0049).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ImageTransformTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly SKColor White = new(255, 255, 255);

    /// <summary>The results in the host's transform cache, as paths relative to the cache folder.</summary>
    internal static List<string> Cached(OrvanoAppFactory host)
    {
        var folder = Path.Combine(host.StorageRoot, "cache", "projects");
        return Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Path.Combine(host.StorageRoot, "cache"), f).Replace('\\', '/')).Order(StringComparer.Ordinal)]
            : [];
    }

    internal static long Produced(OrvanoAppFactory host) => host.Services.GetRequiredService<TransformGate>().Produced;

    internal static async Task WaitForCacheAsync(OrvanoAppFactory host)
    {
        var cache = host.Services.GetRequiredService<TransformCache>();
        for (var i = 0; i < 200 && !cache.Ready; i++)
        {
            await Task.Delay(25, Cancel);
        }

        Assert.True(cache.Ready, "the transform cache scan did not finish");
    }

    private static async Task<(byte[] Bytes, HttpResponseMessage Response)> GetAsync(HttpClient client, HttpRequestMessage request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.SendAsync(request, Cancel);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadAsByteArrayAsync(Cancel), response);
    }

    [Fact]
    public async Task A_download_with_transform_parameters_answers_a_resized_converted_image_on_both_surfaces()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var original = Image(1200, 800);
        var id = (await client.UploadAsync(key, project, original, "photo.jpeg", "image/jpeg")).GetProperty("id").GetString()!;

        var (bytes, response) = await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=300&format=webp", key, project));
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment; filename=\"photo.webp\"; filename*=UTF-8''photo.webp", Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox; frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true }, response.Headers.CacheControl?.ToString());
        Assert.NotNull(response.Content.Headers.LastModified);
        Assert.Matches($"^\"{Sha256(original)}-[0-9a-f]{{16}}\"$", response.Headers.ETag?.Tag);
        Assert.Equal((SKEncodedImageFormat.Webp, 300, 200), Read(bytes));

        (bytes, response) = await GetAsync(client, Console(HttpMethod.Get, $"/photos/files/{id}/content?w=100&h=100", admin, project));
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((SKEncodedImageFormat.Jpeg, 100, 100), Read(bytes));

        // cover crops the centre: the left quarter of a red|blue image is gone, so the edges stay red and blue.
        Assert.True(PixelAt(bytes, 2, 50).Red > 200 && PixelAt(bytes, 97, 50).Blue > 200);

        // Without parameters the original comes back byte for byte; other query keys and other spellings are ignored.
        (bytes, _) = await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?W=10&x=1", key, project));
        Assert.Equal(original, bytes);
    }

    [Fact]
    public async Task The_size_rules_formats_orientation_and_metadata_hold()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        async Task<string> Upload(byte[] bytes, string name, string type) =>
            (await client.UploadAsync(key, project, bytes, name, type)).GetProperty("id").GetString()!;
        async Task<byte[]> Get(string id, string query) =>
            (await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?{query}", key, project))).Bytes;

        var jpeg = await Upload(Image(1200, 800), "a.jpg", "image/jpeg");
        Assert.Equal((SKEncodedImageFormat.Jpeg, 100, 67), Read(await Get(jpeg, "w=100&h=100&fit=contain")));
        Assert.Equal((SKEncodedImageFormat.Jpeg, 100, 100), Read(await Get(jpeg, "w=100&h=100&fit=fill")));
        Assert.Equal((SKEncodedImageFormat.Jpeg, 150, 100), Read(await Get(jpeg, "h=100&fit=fill"))); // one side forces contain
        Assert.Equal((SKEncodedImageFormat.Jpeg, 1200, 800), Read(await Get(jpeg, "w=4000&h=4000&fit=contain"))); // never enlarges
        Assert.Equal((SKEncodedImageFormat.Jpeg, 800, 800), Read(await Get(jpeg, "w=4000&h=4000"))); // cover keeps the box's shape, shrunk to fit
        Assert.Equal((SKEncodedImageFormat.Png, 1200, 800), Read(await Get(jpeg, "format=png")));
        Assert.True((await Get(jpeg, "w=300&q=10")).Length < (await Get(jpeg, "w=300&q=95")).Length);

        // Orientation 6 turns a 200x100 photo into a 100x200 picture, and the EXIF block does not survive.
        var turned = await Upload(JpegWithOrientation(200, 100, 6), "turned.jpg", "image/jpeg");
        var output = await Get(turned, "format=jpeg");
        Assert.Equal((SKEncodedImageFormat.Jpeg, 100, 200), Read(output));
        Assert.DoesNotContain("Exif", System.Text.Encoding.Latin1.GetString(output), StringComparison.Ordinal);

        // A transparent PNG to JPEG lands on white; a GIF's origin is PNG; a WebP stays WebP.
        var png = await Upload(Image(40, 40, SKEncodedImageFormat.Png, transparent: true), "clear.png", "image/png");
        Assert.Equal(White, PixelAt(await Get(png, "format=jpeg&q=100"), 5, 5));
        Assert.Equal((SKEncodedImageFormat.Png, 40, 40), Read(await Get(png, "format=origin")));
        var gif = await Upload(Gif(3, 2, frames: 3), "anim.gif", "image/gif");
        Assert.Equal((SKEncodedImageFormat.Png, 3, 2), Read(await Get(gif, "w=10")));
        var webp = await Upload(Image(64, 32, SKEncodedImageFormat.Webp), "a.webp", "image/webp");
        Assert.Equal((SKEncodedImageFormat.Webp, 32, 16), Read(await Get(webp, "w=32")));
    }

    [Fact]
    public async Task Bad_parameters_answer_400_before_any_lookup()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Image(10, 10), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;

        foreach (var (path, field, code) in new[]
        {
            ($"photos/files/{id}/content?w=0", "w", "invalid"),
            ($"photos/files/{id}/content?w=", "w", "invalid"),
            ($"photos/files/{id}/content?h=4097", "h", "out_of_range"),
            ($"photos/files/{id}/content?fit=Cover", "fit", "invalid"),
            ($"photos/files/{id}/content?format=gif", "format", "invalid"),
            ($"photos/files/{id}/content?q=1&q=2", "q", "repeated"),
            ("nosuchbucket/files/fil_00000000000000000000000000/content?w=x", "w", "invalid"),
            ($"photos/files/{id}/url?q=0", "q", "invalid"),
        })
        {
            var problem = await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Files(HttpMethod.Get, path, key, project)), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
            Assert.Equal((field, code, "query"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString(), error.GetProperty("in").GetString()));
        }
    }

    [Fact]
    public async Task A_matching_etag_answers_304_and_range_answers_206_on_the_output()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Image(400, 400), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var (bytes, response) = await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=50&format=png", key, project));
        var etag = response.Headers.ETag!;
        var made = Produced(host);

        var again = Files(HttpMethod.Get, $"photos/files/{id}/content?w=50&format=png", key, project);
        again.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(again, Cancel)).StatusCode);

        // Another transform of the same file has another ETag.
        var other = Files(HttpMethod.Get, $"photos/files/{id}/content?w=51&format=png", key, project);
        other.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(other, Cancel)).StatusCode);

        var ranged = Files(HttpMethod.Get, $"photos/files/{id}/content?w=50&format=png", key, project);
        ranged.Headers.Range = new RangeHeaderValue(0, 7);
        var (part, partial) = await GetAsync(client, ranged, HttpStatusCode.PartialContent);
        Assert.Equal(bytes[..8], part);
        Assert.Equal(bytes.Length, partial.Content.Headers.ContentRange?.Length);
        Assert.Equal(made + 1, Produced(host)); // only w=51 was made; the 304 and the range were hits
    }

    [Fact]
    public async Task A_second_request_is_a_cache_hit_and_the_cache_holds_only_ids_and_hashes()
    {
        // The ten requests below wait in the queue while the test holds every slot, so give them the longest wait.
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Storage:Transforms:QueueTimeout"] = "00:01:00" });
        await using var _h = host;
        using var client = host.Client();
        await WaitForCacheAsync(host);
        var (project, key) = await client.StorageProjectAsync(admin);
        var image = Image(300, 200);
        var id = (await client.UploadAsync(key, project, image, "Secret Name.jpg", "image/jpeg")).GetProperty("id").GetString()!;

        var first = (await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=30", key, project))).Bytes;
        var made = Produced(host);
        var second = (await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=30&fit=cover&q=80", key, project))).Bytes;
        Assert.Equal(first, second);
        Assert.Equal(made, Produced(host));

        var cached = Assert.Single(Cached(host));
        Assert.Matches($"^projects/{project}/bkt_[0-9a-hjkmnp-tv-z]{{26}}/[0-9a-f]{{2}}/[0-9a-f]{{32}}/[0-9a-f]{{64}}\\.jpg$", cached);
        Assert.DoesNotContain("Secret", cached, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(host.StorageRoot, "cache", "tmp")));

        // Ten identical requests at once make one transform. Every slot stays held until all ten have joined it: a
        // transform that finished early would leave a request that missed the cache but had not joined yet to start
        // a second one, which is the race this sharing does not cover.
        var slots = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value.Transforms.MaxConcurrent;
        var gate = host.Services.GetRequiredService<TransformGate>();
        var made2 = Produced(host);
        var hold = new TaskCompletionSource<TransformResult>();
        var held = Enumerable.Range(0, slots).Select(i => gate.Join($"/held/{i}", ProjectId.New(), credentialed: true, () => hold.Task)).ToList();
        try
        {
            await WaitUntilAsync(() => Produced(host) == made2 + slots, "the held transforms never took their slots");
            var sends = Enumerable.Range(0, 10).Select(_ => client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=31", key, project), Cancel)).ToList();
            await WaitUntilAsync(() => Joined(gate) == 10, "the ten requests never joined one transform");
            hold.SetResult(new TransformResult("/nothing", false));
            var answers = await Task.WhenAll(sends);
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            Assert.Equal(made2 + slots + 1, Produced(host));
        }
        finally
        {
            hold.TrySetResult(new TransformResult("/nothing", false));
            held.ForEach(TransformGate.Leave);
        }
    }

    /// <summary>The callers waiting on the transforms in flight that the test did not start itself, read under the gate's lock.</summary>
    private static int Joined(TransformGate gate)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        var inFlight = (Dictionary<string, TransformWork>)typeof(TransformGate).GetField("_inFlight", Private)!.GetValue(gate)!;
        var gateLock = (Lock)typeof(TransformGate).GetField("_lock", Private)!.GetValue(gate)!;
        var callers = 0;
        lock (gateLock)
        {
            foreach (var (path, work) in inFlight)
            {
                if (!path.StartsWith("/held/", StringComparison.Ordinal))
                {
                    lock (work)
                    {
                        callers += work.Callers;
                    }
                }
            }
        }

        return callers;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 600 && !condition(); i++)
        {
            await Task.Delay(50, Cancel);
        }

        Assert.True(condition(), message);
    }

    [Fact]
    public async Task Two_projects_with_the_same_names_and_bytes_never_share_a_result_and_a_replace_serves_the_new_image()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (one, oneKey) = await client.StorageProjectAsync(admin, name: "One");
        var (two, twoKey) = await client.StorageProjectAsync(admin, name: "Two");
        var image = Image(200, 200);
        var a = (await client.UploadAsync(oneKey, one, image, "same.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var b = (await client.UploadAsync(twoKey, two, image, "same.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{a}/content?w=20", oneKey, one));
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{b}/content?w=20", twoKey, two));
        var cached = Cached(host);
        Assert.Equal(2, cached.Count);
        Assert.Single(cached, c => c.StartsWith($"projects/{one}/", StringComparison.Ordinal));
        Assert.Single(cached, c => c.StartsWith($"projects/{two}/", StringComparison.Ordinal));

        // A replace gets a new blob, so the old result is never served again.
        var replaced = Image(100, 300, SKEncodedImageFormat.Png);
        await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, $"photos/files/{a}/content", oneKey, one, content: Form(replaced, "same.png")), Cancel), HttpStatusCode.OK, Cancel);
        var (bytes, response) = await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{a}/content?w=20", oneKey, one));
        Assert.Equal((SKEncodedImageFormat.Png, 20, 60), Read(bytes));
        Assert.StartsWith($"\"{Sha256(replaced)}-", response.Headers.ETag?.Tag, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deleting_a_file_a_bucket_or_a_project_empties_its_cache_folders()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "docs" });
        var a = (await client.UploadAsync(key, project, Image(50, 50), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var b = (await client.UploadAsync(key, project, Image(50, 50), "b.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var c = (await client.UploadAsync(key, project, Image(50, 50), "c.jpg", "image/jpeg", bucket: "docs")).GetProperty("id").GetString()!;
        foreach (var (bucket, id) in new[] { ("photos", a), ("photos", b), ("docs", c) })
        {
            await GetAsync(client, Files(HttpMethod.Get, $"{bucket}/files/{id}/content?w=10", key, project));
        }

        Assert.Equal(3, Cached(host).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Files(HttpMethod.Delete, $"photos/files/{a}", key, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, Cached(host).Count);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Console(HttpMethod.Delete, "/docs", admin, project), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(Cached(host));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AuthTestSupport.Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("storage_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(Cached(host));
    }

    [Fact]
    public async Task A_guest_miss_is_cached_only_when_asked_twice_and_a_zero_cap_keeps_nothing()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await WaitForCacheAsync(host);
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", @public = true });
        var id = (await client.UploadAsync(key, project, Image(80, 80), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var plain = $"/v1/storage/files/{project}/photos/{id}?w=8";

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(plain, Cancel)).StatusCode);
        Assert.Empty(Cached(host));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(plain, Cancel)).StatusCode);
        Assert.Single(Cached(host));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(host.StorageRoot, "cache", "tmp")));

        var (off, _, offAdmin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:CacheMaxBytes"] = "0" });
        await using var _o = off;
        using var offClient = off.Client();
        var (offProject, offKey) = await offClient.StorageProjectAsync(offAdmin);
        var offId = (await offClient.UploadAsync(offKey, offProject, Image(80, 80), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal((SKEncodedImageFormat.Jpeg, 8, 8), Read((await GetAsync(offClient, Files(HttpMethod.Get, $"photos/files/{offId}/content?w=8", offKey, offProject))).Bytes));
        }

        Assert.Empty(Cached(off));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(off.StorageRoot, "cache", "tmp")));
    }

    [Fact]
    public async Task An_unusable_cache_folder_still_serves_transforms()
    {
        var blocker = Path.Combine(Path.GetTempPath(), $"orvano-cache-blocker-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blocker, "not a folder", Cancel);
        try
        {
            var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:CachePath"] = blocker });
            await using var _h = host;
            using var client = host.Client();
            var (project, key) = await client.StorageProjectAsync(admin);
            var id = (await client.UploadAsync(key, project, Image(80, 80), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
            Assert.Equal((SKEncodedImageFormat.Jpeg, 8, 8), Read((await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=8", key, project))).Bytes));
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    [Fact]
    public async Task A_signed_transform_link_serves_only_its_transform()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Image(400, 200), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;

        var signing = await JsonAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url?q=80&w=40&format=webp", key, project), Cancel), HttpStatusCode.OK, Cancel);
        var url = signing.GetProperty("url").GetString()!;
        Assert.Matches($"^{OrvanoAppFactory.TestPublicUrl}/v1/storage/files/{project}/photos/{id}\\?w=40&format=webp&q=80&expires=[0-9]+&signature=[A-Za-z0-9_-]{{43}}$", url);
        var path = PathOf(url);
        var (bytes, response) = await GetAsync(client, new HttpRequestMessage(HttpMethod.Get, path));
        Assert.Equal((SKEncodedImageFormat.Webp, 40, 20), Read(bytes));
        Assert.Equal("cross-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));

        // A spelling that normalizes alike works; any other change is a 404.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path.Replace("&q=80", "", StringComparison.Ordinal), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path.Replace("format=webp", "format=webp&fit=cover", StringComparison.Ordinal), Cancel)).StatusCode);
        foreach (var changed in new[]
        {
            path.Replace("w=40", "w=41", StringComparison.Ordinal),
            path.Replace("w=40&", "", StringComparison.Ordinal),
            path.Replace("format=webp", "format=png", StringComparison.Ordinal),
            path.Replace("q=80", "q=81", StringComparison.Ordinal),
            path.Replace("?w=40", "?h=40&w=40", StringComparison.Ordinal),
            path[..path.IndexOf('?', StringComparison.Ordinal)] + path[path.IndexOf("&expires", StringComparison.Ordinal)..].Replace("&expires", "?expires", StringComparison.Ordinal),
        })
        {
            await ProblemAsync(await client.GetAsync(changed, Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        }

        // A v1 link (no transform) refuses parameters.
        var plain = PathOf(await client.SignUrlAsync(key, project, "photos", id));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(plain, Cancel)).StatusCode);
        await ProblemAsync(await client.GetAsync(plain.Replace("?expires", "?w=10&expires", StringComparison.Ordinal), Cancel), HttpStatusCode.NotFound, "storage.file_not_found");

        // sign_url with parameters for a file Orvano cannot transform is 422.
        var text = (await client.UploadAsync(key, project, "hello"u8.ToArray(), "a.txt", "text/plain")).GetProperty("id").GetString()!;
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{text}/url?w=10", key, project), Cancel), HttpStatusCode.UnprocessableEntity, "storage.transform_unsupported");
    }

    [Fact]
    public async Task A_link_query_is_checked_in_order_unknown_key_then_bad_value_then_expiry_then_the_file()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", @public = true });
        var id = (await client.UploadAsync(key, project, Image(100, 100), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var plain = $"/v1/storage/files/{project}/photos/{id}";

        // A public bucket's plain link takes any transform.
        Assert.Equal((SKEncodedImageFormat.Png, 10, 10), Read((await GetAsync(client, new HttpRequestMessage(HttpMethod.Get, plain + "?w=10&format=png"))).Bytes));

        var signed = PathOf(await client.SignUrlAsync(key, project, "photos", id, 60));
        clock.Advance(TimeSpan.FromSeconds(120));
        var expired = signed.Replace("?expires", "?w=10&expires", StringComparison.Ordinal);
        await ProblemAsync(await client.GetAsync(expired + "&x=1", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.GetAsync(expired + "&w=11", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.GetAsync(plain + "?w=", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.GetAsync(plain + "?W=10", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, expired.Replace("w=10", "w=0", StringComparison.Ordinal))), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.GetAsync(expired, Cancel), HttpStatusCode.Forbidden, "storage.url_expired");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, $"/v1/storage/files/{project}/nosuch/{id}?w=0")), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.GetAsync($"/v1/storage/files/{project}/nosuch/{id}?w=1", Cancel), HttpStatusCode.NotFound, "storage.file_not_found");
    }

    [Fact]
    public async Task Transforms_are_counted_by_outcome_and_timed()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.storage.transform", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measured.Add(instrument.Name));
        listener.Start();

        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Image(40, 40), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var text = (await client.UploadAsync(key, project, "text"u8.ToArray(), "a.txt", "text/plain")).GetProperty("id").GetString()!;
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=4", key, project));
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=4", key, project));
        await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{text}/content?w=4", key, project), Cancel);
        listener.RecordObservableInstruments();

        // The listener hears every host in the process, so the checks ask only that each measurement was made.
        Assert.Contains("orvano.storage.transforms outcome=made", measured);
        Assert.Contains("orvano.storage.transforms outcome=hit", measured);
        Assert.Contains("orvano.storage.transforms outcome=refused", measured);
        Assert.Contains("orvano.storage.transform.duration", measured);
        Assert.Contains("orvano.storage.transform.cache.bytes", measured);
    }

    [Fact]
    public async Task The_sweep_removes_old_orphan_results_folders_of_gone_projects_and_stale_temporary_files() // covers: AC-11
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await WaitForCacheAsync(host);
        var id = (await client.UploadAsync(key, project, Image(50, 50), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project));
        var live = Assert.Single(Cached(host));
        var bucket = (await JsonAsync(await client.SendAsync(Console(HttpMethod.Get, "/photos", admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("id").GetString()!;

        // Results no file row names (a crash between a delete and its cache delete), a gone project's folder and a
        // temporary file left by a crash mid write.
        var cacheRoot = Path.Combine(host.StorageRoot, "cache");
        var blob = Guid.CreateVersion7().ToString("N");
        var orphan = Path.Combine(cacheRoot, "projects", project, bucket, blob[^2..], blob, new string('a', 64) + ".jpg");
        var goneProject = ProjectId.New().ToString();
        var stray = Path.Combine(cacheRoot, "projects", goneProject, bucket, blob[^2..], blob, new string('b', 64) + ".png");
        var temp = Path.Combine(cacheRoot, "tmp", Guid.NewGuid().ToString("N") + ".part");
        foreach (var file in new[] { orphan, stray, temp })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, [1, 2, 3], Cancel);
        }

        // Young orphans and temporary files stay (a write may be about to rename them); a gone project goes at once.
        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(File.Exists(orphan));
        Assert.True(File.Exists(temp));
        Assert.False(Directory.Exists(Path.Combine(cacheRoot, "projects", goneProject)));

        clock.Advance(TimeSpan.FromDays(2));
        await host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(temp));
        Assert.Equal([live], Cached(host));

        // The live result is still a hit, and the index's total is what is on disk.
        var made = Produced(host);
        await GetAsync(client, Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project));
        Assert.Equal(made, Produced(host));
        Assert.Equal(new FileInfo(Path.Combine(cacheRoot, live)).Length, host.Services.GetRequiredService<TransformCache>().TotalBytes);
    }
}
