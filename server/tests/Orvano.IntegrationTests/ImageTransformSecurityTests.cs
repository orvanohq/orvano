using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using SkiaSharp;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ImageTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0049's security cases: access decides first (AC-6), bombs and caps (AC-5, AC-7), the gate (AC-8), and the store
/// answering other bytes (AC-7, AC-12).
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ImageTransformSecurityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerOnly = new { name = "private", rules = new { read = L("owner"), create = L("users"), update = L("owner"), delete = L("owner") } };

    private static string[] L(params string[] items) => items;

    private static async Task<string> BodyOf(HttpResponseMessage response) => await response.Content.ReadAsStringAsync(Cancel);

    // A problem body without one member (the request ID differs per request).
    private static string Without(string json, string member)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove(member);
        return node.ToJsonString();
    }

    [Fact]
    public async Task A_caller_who_may_not_read_the_file_gets_the_same_404_with_or_without_a_transform()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, OwnerOnly);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        var image = (await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, "private/files", a.AccessToken, project, content: Form(Image(500, 500), "a.jpg", "image/jpeg")), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;
        var text = (await JsonAsync(await client.SendAsync(Files(HttpMethod.Post, "private/files", a.AccessToken, project, content: Form("hi"u8.ToArray(), "a.txt", "text/plain")), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;
        var made = ImageTransformTests.Produced(host);

        foreach (var id in new[] { image, text })
        {
            foreach (var bearer in new[] { b.AccessToken, null })
            {
                // The untransformed answer for this caller (a guest cannot see the bucket at all), and every transform answers the same.
                using var plain = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}/content", bearer, project), Cancel);
                Assert.Equal(HttpStatusCode.NotFound, plain.StatusCode);
                var expected = await BodyOf(plain);
                foreach (var query in new[] { "w=10", "w=10&format=webp", "w=4096&h=4096", "format=origin" })
                {
                    using var transformed = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}/content?{query}", bearer, project), Cancel);
                    Assert.Equal(HttpStatusCode.NotFound, transformed.StatusCode);
                    Assert.Equal(Without(expected, "request_id"), Without(await BodyOf(transformed), "request_id"));
                }
            }

            using var unsigned = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}/url", b.AccessToken, project), Cancel);
            using var signedTransform = await client.SendAsync(Files(HttpMethod.Get, $"private/files/{id}/url?w=10", b.AccessToken, project), Cancel);
            Assert.Equal(HttpStatusCode.NotFound, signedTransform.StatusCode);
            Assert.Equal(Without(await BodyOf(unsigned), "request_id"), Without(await BodyOf(signedTransform), "request_id"));
        }

        // No transform ran and nothing was cached for any of them.
        Assert.Equal(made, ImageTransformTests.Produced(host));
        Assert.Empty(ImageTransformTests.Cached(host));

        // A key without storage:read is refused before anything, as without a transform.
        var (_, noRead) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthRead]);
        var without = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{image}/content", noRead, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        var with = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"private/files/{image}/content?w=10", noRead, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Equal(without.GetProperty("detail").GetString(), with.GetProperty("detail").GetString());

        // An agent token without admin reads under the rules like a guest: the same 404 on the management twin.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        using var agentPlain = await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/storage/buckets/private/files/{image}/content", agent, project), Cancel);
        using var agentTransform = await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/storage/buckets/private/files/{image}/content?w=10", agent, project), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, agentTransform.StatusCode);
        Assert.Equal(Without(await BodyOf(agentPlain), "request_id"), Without(await BodyOf(agentTransform), "request_id"));

        // The owner gets the transform.
        Assert.Equal((SKEncodedImageFormat.Jpeg, 10, 10), Read(await (await client.SendAsync(Files(HttpMethod.Get, $"private/files/{image}/content?w=10", a.AccessToken, project), Cancel)).Content.ReadAsByteArrayAsync(Cancel)));
    }

    [Fact]
    public async Task Types_orvano_does_not_transform_and_damaged_bytes_answer_422()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        async Task<string> Upload(byte[] bytes, string name, string type) =>
            (await client.UploadAsync(key, project, bytes, name, type)).GetProperty("id").GetString()!;

        var svg = await Upload("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"/>"u8.ToArray(), "a.svg", "image/svg+xml");
        var text = await Upload("not an image"u8.ToArray(), "fake.png", "image/png");
        var full = Image(400, 400);
        var cut = await Upload(full[..(full.Length / 2)], "cut.jpg", "image/jpeg");
        var lying = await Upload(Image(20, 20, SKEncodedImageFormat.Png), "lie.png", "image/png");
        await ExecuteAsync(owner, "UPDATE storage.files SET mime_type = 'image/jpeg' WHERE core.typeid('fil', id) = $1", Cancel, lying);

        foreach (var id in new[] { svg, text, cut, lying })
        {
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project), Cancel),
                HttpStatusCode.UnprocessableEntity, "storage.transform_unsupported");
        }

        // A damaged image's 422 is remembered: the repeat answers it with every slot taken.
        var gate = host.Services.GetRequiredService<TransformGate>();
        var hold = new TaskCompletionSource<TransformResult>();
        var held = Enumerable.Range(0, 2).Select(i => gate.Join($"/held/{i}", ProjectId.New(), credentialed: true, () => hold.Task)).ToList();
        var made = gate.Produced;
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{cut}/content?w=10", key, project), Cancel),
            HttpStatusCode.UnprocessableEntity, "storage.transform_unsupported");
        Assert.Equal(made, gate.Produced);
        hold.SetResult(new TransformResult("/nothing", false));
        held.ForEach(TransformGate.Leave);
    }

    [Fact]
    public async Task Decompression_bombs_and_files_over_the_caps_answer_422_quickly()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:MaxInputBytes"] = "1048576" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        async Task<string> Upload(byte[] bytes, string name, string type) =>
            (await client.UploadAsync(key, project, bytes, name, type)).GetProperty("id").GetString()!;

        var bombs = new[]
        {
            await Upload(PngDeclaring(100_000, 100_000), "bomb.png", "image/png"),
            await Upload(JpegDeclaring(65_000, 65_000), "bomb.jpg", "image/jpeg"),
            await Upload(WebpDeclaring(16_000, 16_000), "bomb.webp", "image/webp"),
            await Upload(Gif(65_535, 65_535), "bomb.gif", "image/gif"),
        };
        var watch = Stopwatch.StartNew();
        foreach (var id in bombs)
        {
            var problem = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project), Cancel),
                HttpStatusCode.UnprocessableEntity, "storage.image_too_large");
            Assert.Contains("MaxInputPixels", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"bombs took {watch.Elapsed}");

        // A GIF with thousands of frames gives its first one without reading the rest.
        var frames = await Upload(Gif(2, 2, frames: 20_000), "many.gif", "image/gif");
        var bytes = await (await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{frames}/content?w=2", key, project), Cancel)).Content.ReadAsByteArrayAsync(Cancel);
        Assert.Equal((SKEncodedImageFormat.Png, 2, 2), Read(bytes));

        // Over MaxInputBytes before a byte is read: a PNG with a megabyte of trailing bytes.
        var padded = await Upload([.. Image(4, 4, SKEncodedImageFormat.Png), .. new byte[1_100_000]], "big.png", "image/png");
        var tooBig = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{padded}/content?w=2", key, project), Cancel),
            HttpStatusCode.UnprocessableEntity, "storage.image_too_large");
        Assert.Contains("MaxInputBytes", tooBig.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // An output over MaxOutputPixels: a 4096 by 4096 box from a source that big would be 16.7M pixels; one more is refused.
        var (strict, _, strictAdmin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:MaxOutputPixels"] = "65536" });
        await using var _s = strict;
        using var strictClient = strict.Client();
        var (strictProject, strictKey) = await strictClient.StorageProjectAsync(strictAdmin);
        var large = (await strictClient.UploadAsync(strictKey, strictProject, Image(300, 300), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var output = await ProblemAsync(await strictClient.SendAsync(Files(HttpMethod.Get, $"photos/files/{large}/content?w=300&h=300", strictKey, strictProject), Cancel),
            HttpStatusCode.UnprocessableEntity, "storage.image_too_large");
        Assert.Contains("MaxOutputPixels", output.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await strictClient.SendAsync(Files(HttpMethod.Get, $"photos/files/{large}/content?w=256&h=256", strictKey, strictProject), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_store_answering_other_bytes_than_the_row_is_503_and_never_a_bigger_buffer()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var id = (await client.UploadAsync(key, project, Image(20, 20), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var blob = Assert.Single(host.Blobs()).Replace('\\', '/');
        await host.PlantAsync(blob, [.. Image(20, 20), .. new byte[5_000_000]]);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project), Cancel), HttpStatusCode.ServiceUnavailable, "storage.unavailable");

        await host.PlantAsync(blob, Image(20, 20)[..100]);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=11", key, project), Cancel), HttpStatusCode.ServiceUnavailable, "storage.unavailable");
    }

    [Fact]
    public async Task The_gate_answers_busy_when_full_or_slow_and_keeps_a_slot_for_credentialed_callers()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Storage:Transforms:MaxConcurrent"] = "2",
            ["Storage:Transforms:QueueTimeout"] = "00:00:01",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", @public = true });
        var id = (await client.UploadAsync(key, project, Image(40, 40), "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var gate = host.Services.GetRequiredService<TransformGate>();
        var hold = new TaskCompletionSource<TransformResult>();
        var held = new List<TransformWork>();
        try
        {
            // A guest holds the one slot callers with no credential may take: the next guest waits and gets 503 busy...
            held.Add(gate.Join("/held/guest", ProjectId.New(), credentialed: false, () => hold.Task));
            await WaitUntilAsync(() => gate.Produced >= 1);
            using var busy = await client.GetAsync($"/v1/storage/files/{project}/photos/{id}?w=10", Cancel);
            await ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "storage.transform_busy");
            Assert.Equal("5", Assert.Single(busy.Headers.GetValues("Retry-After")));

            // ...while a caller with a credential still gets the last slot.
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project), Cancel)).StatusCode);

            // With both slots held a credentialed caller waits QueueTimeout, then 503.
            held.Add(gate.Join("/held/key", ProjectId.New(), credentialed: true, () => hold.Task));
            await WaitUntilAsync(() => gate.Produced >= 3);
            var watch = Stopwatch.StartNew();
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=11", key, project), Cancel), HttpStatusCode.ServiceUnavailable, "storage.transform_busy");
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(900), $"answered after {watch.Elapsed}");

            // With 4 × MaxConcurrent waiting, one more is refused at once; a cache hit needs no slot.
            held.AddRange(Enumerable.Range(0, 8).Select(i => gate.Join($"/waiting/{i}", ProjectId.New(), credentialed: true, () => hold.Task)));
            watch.Restart();
            await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=12", key, project), Cancel), HttpStatusCode.ServiceUnavailable, "storage.transform_busy");
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(900), $"answered after {watch.Elapsed}");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=10", key, project), Cancel)).StatusCode);
        }
        finally
        {
            hold.TrySetResult(new TransformResult("/nothing", false));
            held.ForEach(TransformGate.Leave);
        }
    }

    [Fact]
    public async Task Transforms_turned_off_answer_422_after_access_and_leave_plain_downloads_alone()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Transforms:Enabled"] = "false" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var image = Image(10, 10);
        var id = (await client.UploadAsync(key, project, image, "a.jpg", "image/jpeg")).GetProperty("id").GetString()!;
        var problem = await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=5", key, project), Cancel),
            HttpStatusCode.UnprocessableEntity, "storage.transform_unsupported");
        Assert.Contains("turned off", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/url?w=5", key, project), Cancel),
            HttpStatusCode.UnprocessableEntity, "storage.transform_unsupported");
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{Wire.Ids.FileId.New()}/content?w=5", key, project), Cancel),
            HttpStatusCode.NotFound, "storage.file_not_found");
        Assert.Equal(image, await (await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel)).Content.ReadAsByteArrayAsync(Cancel));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, Cancel);
        }

        Assert.True(condition(), "the condition never held");
    }

    [Fact]
    public async Task Odd_but_valid_inputs_transform_without_their_metadata_and_never_answer_500() // covers: AC-4, AC-5, AC-7
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        async Task<HttpResponseMessage> Transform(byte[] bytes, string name, string type, string query = "w=20")
        {
            var id = (await client.UploadAsync(key, project, bytes, name, type)).GetProperty("id").GetString()!;
            return await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?{query}", key, project), Cancel);
        }

        static void HasNoMetadata(byte[] output)
        {
            var text = System.Text.Encoding.Latin1.GetString(output);
            foreach (var marker in new[] { "iCCP", "ICCP", "tEXt", "Exif", "Comment" })
            {
                Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
            }
        }

        var p3 = DisplayP3Profile();
        var text = new byte[200_000];
        Array.Fill(text, (byte)'x');
        var cases = new (string Name, byte[] Bytes, string Type, (SKEncodedImageFormat, int, int) Expected)[]
        {
            ("deep.png", HandPng(40, 20, bitDepth: 16), "image/png", (SKEncodedImageFormat.Png, 20, 10)),
            ("interlaced.png", HandPng(40, 20, interlaced: true), "image/png", (SKEncodedImageFormat.Png, 20, 10)),
            ("chunky.png", HandPng(40, 20, chunks: [("tEXt", [.. "Comment"u8.ToArray(), 0, .. text]), ("iCCP", IccpChunk(p3))]), "image/png", (SKEncodedImageFormat.Png, 20, 10)),
            ("bad-exif.jpg", JpegWithOrientation(40, 20, 99), "image/jpeg", (SKEncodedImageFormat.Jpeg, 20, 10)),
            ("icc.webp", ExtendedWebp(profile: p3), "image/webp", (SKEncodedImageFormat.Webp, 16, 16)),
            ("short-animation.webp", ExtendedWebp(animated: true), "image/webp", (SKEncodedImageFormat.Webp, 16, 16)),
        };
        foreach (var (name, bytes, type, expected) in cases)
        {
            using var response = await Transform(bytes, name, type);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{name}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
            var output = await response.Content.ReadAsByteArrayAsync(Cancel);
            Assert.Equal(expected, Read(output));
            HasNoMetadata(output);
        }

        // The interlaced passes land where they belong: red on the left, blue on the right.
        using (var interlaced = await Transform(HandPng(40, 20, interlaced: true), "i.png", "image/png"))
        {
            var output = await interlaced.Content.ReadAsByteArrayAsync(Cancel);
            Assert.True(PixelAt(output, 2, 5).Red > 200 && PixelAt(output, 2, 5).Blue < 50, $"left {PixelAt(output, 2, 5)}");
            Assert.True(PixelAt(output, 17, 5).Blue > 200 && PixelAt(output, 17, 5).Red < 50, $"right {PixelAt(output, 17, 5)}");
        }

        // A profile that is not a profile: transformed or refused, never a server error.
        using (var junk = await Transform(HandPng(40, 20, chunks: [("iCCP", IccpChunk(new byte[300]))]), "junk-icc.png", "image/png"))
        {
            Assert.True(junk.StatusCode is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, $"junk profile: {junk.StatusCode}");
        }

        // An animated WebP whose canvas is over MaxInputPixels is refused from its header, like any other bomb.
        await ProblemAsync(await Transform(ExtendedWebp(animated: true, canvasWidth: 16_000, canvasHeight: 16_000), "huge-animation.webp", "image/webp"),
            HttpStatusCode.UnprocessableEntity, "storage.image_too_large");
    }
}
