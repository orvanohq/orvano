using System.Net;
using System.Text;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tracer of spec 0082: a Next.js site, a source upload, its build, and a request forwarded to its instance.</summary>
public sealed class SiteSsrThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_next_site_builds_from_its_source_goes_to_production_when_ready_and_forwards_requests()
    {
        var executor = new FakeExecutor
        {
            SiteBehavior = (_, _) => Task.FromResult((new SandboxSiteHead(200,
                [new SandboxHeader("Content-Type", "text/html; charset=utf-8"), new SandboxHeader("Set-Cookie", "cart=1; Path=/"),
                    new SandboxHeader("Set-Cookie", "steal=1; Domain=sites.test.localhost")], true, "r-0123456789ab"),
                Encoding.UTF8.GetBytes("<p>rendered</p>"))),
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);

        var site = await client.CreateNextSiteAsync(admin, project);
        Assert.Equal("nextjs", site.GetProperty("framework").GetString());

        var deployment = await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true");
        var id = deployment.GetProperty("id").GetString()!;
        Assert.Equal("nextjs", deployment.GetProperty("kind").GetString());
        Assert.Equal("queued", deployment.GetProperty("status").GetString());
        Assert.Equal(0, deployment.GetProperty("file_count").GetInt32());
        Assert.True(deployment.GetProperty("promote_on_ready").GetBoolean());
        Assert.False(deployment.GetProperty("production").GetBoolean());

        var building = await client.SiteGetAsync(PreviewLabel(id, "shop"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, building.StatusCode);
        Assert.Equal("10", Assert.Single(building.Headers.GetValues("Retry-After")));

        await host.RunBuildsAsync();
        var build = Assert.Single(executor.Builds);
        Assert.Equal(id, build.Spec.BuildId);
        Assert.Equal("/opt/orvano/bin/build-nextjs", Assert.Single(build.Spec.Command));
        Assert.EndsWith("/orvano-runtime-node22:" + Wire.Functions.FunctionRuntimes.ReleaseVersion, build.Spec.BaseImage, StringComparison.Ordinal);

        var ready = await client.SiteDeploymentAsync(admin, project, id);
        Assert.Equal("ready", ready.GetProperty("status").GetString());
        Assert.True(ready.GetProperty("production").GetBoolean());
        var log = await client.SiteLogsAsync(admin, project, id);
        Assert.True(log.GetProperty("done").GetBoolean());
        Assert.Equal(["installing", "a warning"], [.. log.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString())]);

        var page = await client.SendAsync(OnSite(HttpMethod.Get, "shop", "/products?id=7"), Cancel);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("<p>rendered</p>", await page.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("cart=1; Path=/", Assert.Single(page.Headers.GetValues("Set-Cookie")));
        Assert.Equal("nosniff", Assert.Single(page.Headers.GetValues("X-Content-Type-Options")));

        var (sent, _) = Assert.Single(executor.SiteRequests);
        Assert.Equal("sha256:built", sent.ImageId);
        Assert.Equal($"{id}:production", sent.Key);
        Assert.Equal("/products", sent.Request.Path);
        Assert.Equal("id=7", sent.Request.Query);
        Assert.Equal("shop.sites.test.localhost", sent.Request.Host);
        Assert.Equal("shop", sent.Env!["ORVANO_SITE"]);
        Assert.Equal("production", sent.Env!["ORVANO_ENVIRONMENT"]);
        Assert.Equal(id, sent.Env!["ORVANO_DEPLOYMENT"]);
        Assert.Contains(sent.Request.Headers, h => h.Name == "X-Forwarded-Host" && h.Value == "shop.sites.test.localhost");
    }
}
