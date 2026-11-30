using System.Net;
using Orvano.Infrastructure.Api.Contract;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>The <c>/v1/contract</c> endpoints of a running instance (spec 0007, AC-12).</summary>
public sealed class ContractEndpointTests : IAsyncLifetime
{
    private readonly OrvanoAppFactory _host = new(UnreachableDatabase);

    public static TheoryData<string> Paths => ["/v1/contract/openapi", "/v1/contract/events", "/v1/contract/errors"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Each_answers_json_with_an_etag_and_no_cache(string path)
    {
        using var client = _host.CreateClient();

        using var response = await client.GetAsync(path, Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        var etag = response.Headers.ETag;
        Assert.NotNull(etag);
        Assert.False(etag.IsWeak);
        Assert.Matches("^\"[0-9a-f]{32}\"$", etag.Tag);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task The_same_tag_back_answers_304_also_when_weak_or_compressed(string path)
    {
        using var client = _host.CreateClient();
        using var first = await client.GetAsync(path, Cancel);
        var tag = first.Headers.ETag!.Tag;

        foreach (var sent in (string[])[tag, "W/" + tag, tag[..^1] + "-gzip\"", "W/" + tag[..^1] + "-zstd\"", "\"other\", " + tag, "*"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("If-None-Match", sent);
            using var response = await client.SendAsync(request, Cancel);

            Assert.True(response.StatusCode == HttpStatusCode.NotModified, $"{sent} gave {(int)response.StatusCode}.");
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancel));
            Assert.Equal(tag, response.Headers.ETag?.Tag);
            Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        }

        using var stale = new HttpRequestMessage(HttpMethod.Get, path);
        stale.Headers.TryAddWithoutValidation("If-None-Match", "\"0000\"");
        using var fresh = await client.SendAsync(stale, Cancel);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task The_openapi_body_is_the_committed_file()
    {
        using var client = _host.CreateClient();

        var body = await client.GetByteArrayAsync("/v1/contract/openapi", Cancel);

        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(ContractCases.RepoRoot, "contract", ContractDocument.OpenApiFile), Cancel), body);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Another_method_answers_405_with_allow_get(string path)
    {
        using var client = _host.CreateClient();

        using var response = await client.PostAsync(path, null, Cancel);

        await ProblemAsync(response, HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");
        Assert.Contains("GET", response.Content.Headers.Allow);
    }
}
