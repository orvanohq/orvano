using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0083, AC-9, AC-11 and AC-16: the custom domain branch reaches no route of Orvano's, the TLS ask answers only its own network, and a custom origin gets no session.</summary>
public sealed class DomainRoutingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string PeerHeader = "X-Test-Remote-Address";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/")] // No redirect to the console either (spec 0104, AC-9).
    [InlineData("/v1/projects")]
    [InlineData("/v1/domains")]
    [InlineData("/console/")]
    [InlineData("/healthz")]
    [InlineData("/readyz")]
    [InlineData("/mcp")]
    [InlineData("/fn/prj_00000000000000000000000000/hello")]
    [InlineData("/sites/tls/ask?domain=unknown.example.test")]
    [InlineData("/oauth/authorize")]
    [InlineData("/.well-known/oauth-authorization-server")]
    [InlineData("/github/webhook")]
    public async Task No_orvano_route_is_reachable_on_a_custom_host_marked_or_known(string path)
    {
        var dns = new FakeDomainDns();
        var (host, _, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Routing", Cancel);
        await client.AddDomainAsync(admin, project, "pending.example.test");

        foreach (var (domain, marker) in new[] { ("unknown.example.test", true), ("pending.example.test", false), ("pending.example.test", true) })
        {
            var request = OnDomain(HttpMethod.Get, domain, path, marker);
            request.Headers.Add("Cookie", $"{CookieName}={admin.Cookie}");
            request.Headers.Add("Orvano-Project", project);
            request.Headers.Add("Accept", "text/html");
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.StartsWith("text/plain", response.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task The_tls_ask_answers_an_active_domain_only_to_its_own_network()
    {
        var dns = new FakeDomainDns();
        var (host, _, admin) = await StartWithDomainsAsync(postgres, dns,
            configure: services => services.AddTransient<IStartupFilter, RemoteAddressFilter>());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Ask", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive("ask"), query: "?promote=true");
        dns.PublishFor(await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" }));
        await client.VerifyDomainAsync(admin, project, "shop.example.test");

        async Task<HttpStatusCode> Ask(string? peer, string domain)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/sites/tls/ask?domain={Uri.EscapeDataString(domain)}");
            if (peer is not null)
            {
                request.Headers.Add(PeerHeader, peer);
            }

            using var response = await client.SendAsync(request, Cancel);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Ask(null, "shop.example.test"));
        Assert.Equal(HttpStatusCode.OK, await Ask("127.0.0.1", "shop.example.test"));
        Assert.Equal(HttpStatusCode.OK, await Ask("172.18.0.4", "shop.example.test"));
        Assert.Equal(HttpStatusCode.OK, await Ask("fd00::4", "shop.example.test"));
        Assert.Equal(HttpStatusCode.NotFound, await Ask("8.8.8.8", "shop.example.test"));
        Assert.Equal(HttpStatusCode.NotFound, await Ask("2001:4860:4860::8888", "shop.example.test"));
        Assert.Equal(HttpStatusCode.NotFound, await Ask(null, "other.example.test"));
        Assert.Equal(HttpStatusCode.NotFound, await Ask(null, "not a name"));

        // Pending, or verified with no target: no certificate.
        await client.AddDomainAsync(admin, project, "pending.example.test", new { site = "blog" });
        Assert.Equal(HttpStatusCode.NotFound, await Ask(null, "pending.example.test"));
    }

    [Fact]
    public async Task A_session_change_from_a_custom_origin_is_refused_and_a_read_gets_no_cors_headers()
    {
        var (host, _, admin) = await StartWithDomainsAsync(postgres, new FakeDomainDns());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Origins", Cancel);

        var change = Domains(HttpMethod.Post, "", admin, project, new { domain = "x.example.test" });
        change.Headers.Add("Origin", "https://shop.example.test");
        change.Headers.Add("Sec-Fetch-Site", "cross-site");
        await ProblemAsync(await client.SendAsync(change, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        var read = Domains(HttpMethod.Get, "", admin, project);
        read.Headers.Add("Origin", "https://shop.example.test");
        using var answer = await client.SendAsync(read, Cancel);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    /// <summary>Sets the connection's remote address from a test header, before the app's own pipeline (the in memory server has none).</summary>
    // covers: AC-9, AC-4
    [Fact]
    public async Task A_site_domain_follows_promote_and_a_pinned_one_stays_on_its_deployment_with_noindex()
    {
        var dns = new FakeDomainDns();
        var (host, _, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Pins", Cancel);
        await client.CreateSiteAsync(admin, project);
        var v1 = (await client.DeployAsync(admin, project, SpaArchive("v1"), query: "?promote=true")).GetProperty("id").GetString()!;
        var v2 = (await client.DeployAsync(admin, project, SpaArchive("v2"))).GetProperty("id").GetString()!;
        foreach (var (domain, target) in new (string, object)[] { ("live.example.test", new { site = "blog" }), ("pinned.example.test", new { site = "blog", deployment_id = v1 }) })
        {
            dns.PublishFor(await client.AddDomainAsync(admin, project, domain, target));
            await client.VerifyDomainAsync(admin, project, domain);
        }

        async Task<(string Body, bool NoIndex)> Get(string domain, string path = "/")
        {
            using var response = await client.SendAsync(OnDomain(HttpMethod.Get, domain, path), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var noIndex = response.Headers.TryGetValues("X-Robots-Tag", out var robots) && robots.Single() == "noindex";
            return (await response.Content.ReadAsStringAsync(Cancel), noIndex);
        }

        Assert.Equal(("<html>v1</html>", false), await Get("live.example.test"));
        Assert.Equal(("<html>v1</html>", true), await Get("pinned.example.test"));
        // Paths map the same as on the site address.
        Assert.Equal(("<p>about</p>", false), await Get("live.example.test", "/about/"));

        await client.PromoteAsync(admin, project, v2);
        Assert.Equal(("<html>v2</html>", false), await Get("live.example.test"));
        Assert.Equal(("<html>v1</html>", true), await Get("pinned.example.test"));
    }

    // covers: AC-8, AC-11 (a domain verified on another process gets its certificate on its first handshake)
    [Fact]
    public async Task A_domain_verified_on_another_process_is_asked_and_served_without_waiting_for_the_refresh()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns,
            new Dictionary<string, string> { ["Sites:Domains:RefreshSeconds"] = "60" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Elsewhere", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive("elsewhere"), query: "?promote=true");
        await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" });
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("shop.example.test"));

        // Another orvano process verified it: only the database knows, and the periodic refresh is a minute away.
        await SetDomainAsync(owner, project, "shop.example.test", "status = 'verified', verified_at = now(), check_result = 'verified'");

        // An ask miss reads the set again, at most once a second, so the answer turns within a few seconds.
        var started = DateTimeOffset.UtcNow;
        while (await client.AskAsync("shop.example.test") != HttpStatusCode.OK)
        {
            Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5), "the ask never saw the domain verified elsewhere");
            await Task.Delay(200, Cancel);
        }

        Assert.Equal((HttpStatusCode.OK, "<html>elsewhere</html>"), await client.DomainTextAsync("shop.example.test"));
        // A name AC-1 refuses never reaches the set at all.
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("not a name"));
    }

    private sealed class RemoteAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextStep) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var value) && IPAddress.TryParse(value.ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                return nextStep(context);
            });
            next(app);
        };
    }
}
