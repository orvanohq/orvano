using System.Net;
using System.Net.Http.Headers;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0076, AC-10: how a site address maps a request path to a file, and the headers it answers with.</summary>
public sealed class SiteServingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static byte[] App() => Zip(
        ("index.html", "<html>home</html>"),
        ("assets/app.js", "console.log(1);"),
        ("docs/index.html", "<p>docs</p>"),
        ("pricing.html", "<p>pricing</p>"),
        ("404.html", "<p>not here</p>"),
        ("data.json", "{\"a\":1}"),
        ("Case.txt", "upper"));

    private async Task<(OrvanoAppFactory Host, HttpClient Client, TestSession Admin, string Project)> StartAsync()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        return (host, client, admin, project);
    }

    [Fact]
    public async Task Paths_map_to_files_folders_redirects_html_and_the_fallback()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.DeployAsync(admin, project, App(), query: "?fallback=index.html&promote=true");

        Assert.Equal((HttpStatusCode.OK, "<html>home</html>"), await client.SiteTextAsync("blog", "/"));
        Assert.Equal((HttpStatusCode.OK, "console.log(1);"), await client.SiteTextAsync("blog", "/assets/app.js"));
        Assert.Equal((HttpStatusCode.OK, "<p>docs</p>"), await client.SiteTextAsync("blog", "/docs/"));
        Assert.Equal((HttpStatusCode.OK, "<p>pricing</p>"), await client.SiteTextAsync("blog", "/pricing"));
        Assert.Equal((HttpStatusCode.OK, "<html>home</html>"), await client.SiteTextAsync("blog", "/users/7"));
        Assert.Equal((HttpStatusCode.NotFound, "<p>not here</p>"), await client.SiteTextAsync("blog", "/missing.js"));
        Assert.Equal((HttpStatusCode.NotFound, "<p>not here</p>"), await client.SiteTextAsync("blog", "/case.txt"));
        Assert.Equal((HttpStatusCode.OK, "upper"), await client.SiteTextAsync("blog", "/Case.txt"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog", "/__orvano/other")).Status);

        using var redirect = await client.SiteGetAsync("blog", "/docs?tab=1");
        Assert.Equal(HttpStatusCode.PermanentRedirect, redirect.StatusCode);
        Assert.Equal("/docs/?tab=1", redirect.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Without_a_fallback_or_404_page_a_miss_is_plain_text_404()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.DeployAsync(admin, project, Zip(("index.html", "home")), query: "?promote=true");

        using var miss = await client.SiteGetAsync("blog", "/users/7");
        Assert.Equal(HttpStatusCode.NotFound, miss.StatusCode);
        Assert.StartsWith("text/plain", miss.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_answer_carries_its_type_etag_caching_and_security_headers_and_honours_conditions_and_ranges()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.DeployAsync(admin, project, App(), query: "?promote=true");

        using var js = await client.SiteGetAsync("blog", "/assets/app.js");
        Assert.Equal("text/javascript; charset=utf-8", js.Content.Headers.ContentType!.ToString());
        Assert.True(js.Headers.CacheControl is { Public: true, MustRevalidate: true, MaxAge.TotalSeconds: 0 }, js.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", Assert.Single(js.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("strict-origin-when-cross-origin", Assert.Single(js.Headers.GetValues("Referrer-Policy")));
        Assert.False(js.Headers.Contains("Set-Cookie"));
        Assert.False(js.Headers.Contains("Content-Security-Policy"));
        var etag = js.Headers.ETag!;
        Assert.False(etag.IsWeak);
        Assert.Equal(66, etag.Tag.Length);

        Assert.Equal("application/json; charset=utf-8", (await client.SiteGetAsync("blog", "/data.json")).Content.Headers.ContentType!.ToString());

        var conditional = OnSite(HttpMethod.Get, "blog", "/assets/app.js");
        conditional.Headers.IfNoneMatch.Add(etag);
        using var notModified = await client.SendAsync(conditional, Cancel);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        var ranged = OnSite(HttpMethod.Get, "blog", "/assets/app.js");
        ranged.Headers.Range = new RangeHeaderValue(0, 6);
        using var partial = await client.SendAsync(ranged, Cancel);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("console", await partial.Content.ReadAsStringAsync(Cancel));

        using var head = await client.SendAsync(OnSite(HttpMethod.Head, "blog", "/assets/app.js"), Cancel);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task Only_get_and_head_are_served()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.DeployAsync(admin, project, App(), query: "?promote=true");

        using var post = await client.SendAsync(OnSite(HttpMethod.Post, "blog", "/"), Cancel);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.Equal(["GET", "HEAD"], post.Content.Headers.Allow.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_unknown_site_an_unknown_deployment_and_a_site_with_no_production_answer_404()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var deployment = (await client.DeployAsync(admin, project, App())).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("nope")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync(PreviewLabel(deployment, "nope"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("01jf0000000000000000000000--blog")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("bad--label--blog")).Status);
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync(PreviewLabel(deployment))).Status);
    }

    [Fact]
    public async Task A_tar_gz_with_one_top_folder_and_mac_leftovers_serves_from_inside_the_folder()
    {
        var (host, client, admin, project) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var deployment = await client.DeployAsync(admin, project, TarGz(TarFile("out/index.html", "tar home"), TarFile("out/.DS_Store", "junk")), query: "?promote=true");

        Assert.Equal("tar_gz", deployment.GetProperty("archive_format").GetString());
        Assert.Equal(1, deployment.GetProperty("file_count").GetInt32());
        Assert.Equal((HttpStatusCode.OK, "tar home"), await client.SiteTextAsync("blog", "/"));
    }

    [Fact]
    public async Task Site_requests_count_in_their_own_rate_limit_tier()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Api:RateLimits:SiteRequests"] = "2",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, App(), query: "?promote=true");

        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync("blog")).Status);
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync("blog")).Status);
        using var refused = await client.SiteGetAsync("blog");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.True(refused.Headers.Contains("Retry-After"));

        // The API's own budget is untouched.
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, "", admin, project), Cancel), HttpStatusCode.OK, Cancel);
    }
}
