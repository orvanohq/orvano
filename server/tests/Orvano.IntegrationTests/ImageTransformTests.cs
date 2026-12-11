using System.Net;
using SkiaSharp;
using static Orvano.IntegrationTests.ImageTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Image transforms on downloads (spec 0049).</summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class ImageTransformTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_download_with_transform_parameters_answers_a_resized_converted_image_on_both_surfaces()
    {
        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var original = Image(1200, 800);
        var id = (await client.UploadAsync(key, project, original, "photo.jpeg", "image/jpeg")).GetProperty("id").GetString()!;

        using (var response = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content?w=300&format=webp", key, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("attachment; filename=\"photo.webp\"; filename*=UTF-8''photo.webp", Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            Assert.StartsWith($"\"{Sha256(original)}-", response.Headers.ETag?.Tag, StringComparison.Ordinal);
            var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
            Assert.Equal((SKEncodedImageFormat.Webp, 300, 200), Read(bytes));
        }

        using (var response = await client.SendAsync(Console(HttpMethod.Get, $"/photos/files/{id}/content?w=100&h=100", admin, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
            Assert.Equal((SKEncodedImageFormat.Jpeg, 100, 100), Read(bytes));
        }

        // Without parameters the original comes back byte for byte.
        using (var response = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel))
        {
            Assert.Equal(original, await response.Content.ReadAsByteArrayAsync(Cancel));
        }
    }
}
