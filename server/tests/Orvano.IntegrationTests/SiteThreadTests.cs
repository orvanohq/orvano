using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tracer of spec 0076: a site, an upload, its preview, a promote and the production address.</summary>
public sealed class SiteThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_creates_a_site_uploads_a_deployment_and_serves_it_on_preview_then_production()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);

        var site = await client.CreateSiteAsync(admin, project);
        Assert.StartsWith("sit_", site.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("http://blog.sites.test.localhost", site.GetProperty("url").GetString());

        var none = await client.SiteGetAsync("blog");
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);

        var deployment = await client.DeployAsync(admin, project, SpaArchive(), query: "?fallback=index.html");
        var id = deployment.GetProperty("id").GetString()!;
        Assert.StartsWith("sdp_", id, StringComparison.Ordinal);
        Assert.False(deployment.GetProperty("production").GetBoolean());
        Assert.Equal(3, deployment.GetProperty("file_count").GetInt32());
        Assert.Equal($"http://{PreviewLabel(id)}.sites.test.localhost", deployment.GetProperty("url").GetString());

        var preview = await client.SiteGetAsync(PreviewLabel(id));
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("<html>v1</html>", await preview.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("text/html; charset=utf-8", preview.Content.Headers.ContentType!.ToString());
        Assert.Equal("noindex", Assert.Single(preview.Headers.GetValues("X-Robots-Tag")));

        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteGetAsync("blog")).StatusCode);
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/blog/deployments/{id}/promote", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        var production = await client.SiteGetAsync("blog", "/deep/link");
        Assert.Equal(HttpStatusCode.OK, production.StatusCode);
        Assert.Equal("<html>v1</html>", await production.Content.ReadAsStringAsync(Cancel));
        Assert.False(production.Headers.Contains("X-Robots-Tag"));
        Assert.Equal(3, host.SiteFilesOnDisk().Length);
    }
}
