using System.Net;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tracer of spec 0083: add a domain to a site, prove it, and serve the site on it.</summary>
public sealed class DomainThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_adds_a_domain_proves_it_and_the_site_answers_on_it()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Domains", Cancel);
        await client.CreateSiteAsync(admin, project);
        var deployment = await client.DeployAsync(admin, project, SpaArchive("shop"), query: "?promote=true");
        Assert.True(deployment.GetProperty("production").GetBoolean());

        var added = await client.AddDomainAsync(admin, project, "Shop.Example.TEST.", new { site = "blog" });
        Assert.StartsWith("dom_", added.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("shop.example.test", added.GetProperty("domain").GetString());
        Assert.Equal("https://shop.example.test", added.GetProperty("url").GetString());
        Assert.Equal("pending", added.GetProperty("status").GetString());
        Assert.False(added.GetProperty("active").GetBoolean());
        Assert.Equal("_orvano-challenge.shop.example.test", added.GetProperty("verification").GetProperty("record_name").GetString());
        Assert.StartsWith("orvano-verify=", added.GetProperty("verification").GetProperty("record_value").GetString(), StringComparison.Ordinal);
        Assert.Equal("CNAME", added.GetProperty("routing")[0].GetProperty("record_type").GetString());
        Assert.Equal("orvano.test", added.GetProperty("routing")[0].GetProperty("record_value").GetString());

        // Pending: nothing is served and Caddy gets no certificate.
        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test")).Status);
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("shop.example.test"));

        var missing = await client.VerifyDomainAsync(admin, project, "shop.example.test");
        Assert.Equal("pending", missing.GetProperty("status").GetString());
        Assert.Equal("record_missing", missing.GetProperty("verification").GetProperty("result").GetString());

        dns.PublishFor(added);
        await host.ExpireVerifyCooldownAsync(owner, project);
        var verified = await client.VerifyDomainAsync(admin, project, "shop.example.test");
        Assert.Equal("verified", verified.GetProperty("status").GetString());
        Assert.True(verified.GetProperty("active").GetBoolean());
        Assert.Equal("verified", verified.GetProperty("verification").GetProperty("result").GetString());

        Assert.Equal(HttpStatusCode.OK, await client.AskAsync("shop.example.test"));
        var served = await client.DomainTextAsync("shop.example.test", "/");
        Assert.Equal(HttpStatusCode.OK, served.Status);
        Assert.Equal("<html>shop</html>", served.Body);

        // The host alone routes too (no marker), and an API path on it is the site's, never the API.
        Assert.Equal(HttpStatusCode.OK, (await client.DomainTextAsync("shop.example.test", "/about/", marker: false)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test", "/v1/projects")).Status);

        Assert.Equal(["domain.created", "domain.verified"], await DomainOutboxAsync(owner, project));
        Assert.Equal(["domain.created", "domain.verified"], await DomainAuditAsync(owner, project));
    }
}
