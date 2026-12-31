using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0076, AC-6, AC-13 and AC-17: the host branch, the cookie and CSRF wall, the TLS ask and the startup check.</summary>
public sealed class SiteIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static byte[] Page() => Zip(("index.html", "home"), ("404.html", "site 404"));

    [Theory]
    [InlineData("/v1/projects")]
    [InlineData("/v1/sites")]
    [InlineData("/console/")]
    [InlineData("/healthz")]
    [InlineData("/readyz")]
    [InlineData("/mcp")]
    [InlineData("/sites/tls/ask?domain=blog.sites.test.localhost")]
    [InlineData("/oauth/authorize")]
    public async Task No_orvano_route_is_reachable_on_a_site_host_and_no_cookie_is_read_or_set(string path)
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, Page(), query: "?promote=true");

        var request = OnSite(HttpMethod.Get, "blog", path);
        request.Headers.Add("Cookie", $"{CookieName}={admin.Cookie}");
        request.Headers.Add("Orvano-Project", project);
        // The contract check matches by path whatever the host; on a site host these paths are the site's, not the API's.
        using var response = await client.SendAsync(ContractCheck.Skip(request), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("site 404", await response.Content.ReadAsStringAsync(Cancel));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_browser_on_the_plain_address_of_a_site_gets_the_site_and_never_the_console()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var id = (await client.DeployAsync(admin, project, Page(), query: "?promote=true")).GetProperty("id").GetString()!;

        // Production, a preview and a name no site has (spec 0104, AC-9).
        foreach (var (label, status) in new[] { ("blog", HttpStatusCode.OK), (PreviewLabel(id), HttpStatusCode.OK), ("nobody", HttpStatusCode.NotFound) })
        {
            var request = OnSite(HttpMethod.Get, label);
            request.Headers.Add("Accept", "text/html");
            using var response = await client.SendAsync(ContractCheck.Skip(request), Cancel);
            Assert.Equal(status, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
    }

    [Fact]
    public async Task A_preview_answer_is_not_indexed_and_a_production_one_is()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var id = (await client.DeployAsync(admin, project, Page(), query: "?promote=true")).GetProperty("id").GetString()!;

        using var preview = await client.SiteGetAsync(PreviewLabel(id));
        Assert.Equal("noindex", Assert.Single(preview.Headers.GetValues("X-Robots-Tag")));
        using var production = await client.SiteGetAsync("blog");
        Assert.False(production.Headers.Contains("X-Robots-Tag"));
    }

    [Fact]
    public async Task A_session_change_from_a_site_origin_is_refused_and_a_read_gets_no_cors_headers()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);

        var change = Sites(HttpMethod.Post, "", admin, project, new { name = "blog" });
        change.Headers.Add("Origin", "http://evil.sites.test.localhost");
        change.Headers.Add("Sec-Fetch-Site", "same-site");
        await ProblemAsync(await client.SendAsync(change, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        var read = Sites(HttpMethod.Get, "", admin, project);
        read.Headers.Add("Origin", "http://evil.sites.test.localhost");
        using var answer = await client.SendAsync(read, Cancel);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task The_tls_ask_answers_only_for_live_sites()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.CreateSiteAsync(admin, project, "empty");
        var id = (await client.DeployAsync(admin, project, Page(), query: "?promote=true")).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, await AskAsync(client, "blog.sites.test.localhost"));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(client, "BLOG.sites.test.localhost."));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(client, $"{PreviewLabel(id)}.sites.test.localhost"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, "empty.sites.test.localhost"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, "nope.sites.test.localhost"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, "a.blog.sites.test.localhost"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, "orvano.test"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, null));
    }

    [Fact]
    public async Task On_a_public_sites_domain_the_ask_leaves_previews_out_unless_turned_on()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Sites:BaseUrl"] = "https://sites.example.com" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var id = (await client.DeployAsync(admin, project, Page(), query: "?promote=true")).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, await AskAsync(client, "blog.sites.example.com"));
        Assert.Equal(HttpStatusCode.NotFound, await AskAsync(client, $"{PreviewLabel(id)}.sites.example.com"));
    }

    [Theory]
    [InlineData("https://orvano.test")]
    [InlineData("https://test")]
    public async Task Startup_refuses_a_sites_url_that_shares_the_public_host(string baseUrl)
    {
        await using var factory = Create(UnreachableDatabase, new Dictionary<string, string> { ["Sites:BaseUrl"] = baseUrl }, withProbes: false);
        var failure = factory.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains("Sites:BaseUrl", failure.Message, StringComparison.Ordinal);
    }

    private static async Task<HttpStatusCode> AskAsync(HttpClient client, string? domain)
    {
        var path = domain is null ? "/sites/tls/ask" : $"/sites/tls/ask?domain={Uri.EscapeDataString(domain)}";
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, path), Cancel);
        Assert.StartsWith("text/plain", response.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
        return response.StatusCode;
    }
}
