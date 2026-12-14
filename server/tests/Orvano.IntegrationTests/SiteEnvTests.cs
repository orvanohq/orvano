using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0076, AC-9: the two environments, their rules, and env.js and env.json by address.</summary>
public sealed class SiteEnvTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Env_js_and_env_json_answer_the_environment_of_the_address_escaped_and_cached_by_etag()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project, body: new
        {
            name = "blog",
            env_production = Env(("API_URL", "https://api.example.com"), ("A_TAG", "</script><b>&")),
            env_preview = Env(("API_URL", "https://staging.example.com")),
        });
        var id = (await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true")).GetProperty("id").GetString()!;

        using var js = await client.SiteGetAsync("blog", "/__orvano/env.js");
        Assert.Equal("text/javascript; charset=utf-8", js.Content.Headers.ContentType!.ToString());
        Assert.Equal("no-cache", js.Headers.CacheControl!.ToString());
        var text = await js.Content.ReadAsStringAsync(Cancel);
        Assert.Equal("window.__ORVANO_ENV__ = Object.freeze({\"API_URL\":\"https://api.example.com\",\"A_TAG\":\"\\u003C/script\\u003E\\u003Cb\\u003E\\u0026\",\"ORVANO_ENVIRONMENT\":\"production\"});\n",
            text);
        Assert.DoesNotContain("</script>", text, StringComparison.Ordinal);

        var conditional = OnSite(HttpMethod.Get, "blog", "/__orvano/env.js");
        conditional.Headers.IfNoneMatch.Add(js.Headers.ETag!);
        using var same = await client.SendAsync(conditional, Cancel);
        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);

        var preview = await client.SiteTextAsync(PreviewLabel(id), "/__orvano/env.json");
        Assert.Equal((HttpStatusCode.OK, "{\"API_URL\":\"https://staging.example.com\",\"ORVANO_ENVIRONMENT\":\"preview\"}"), preview);

        // An update replaces one environment's whole map, reaches the next request on this process, and logs names only.
        var updated = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Patch, "/blog", admin, project, new { env_production = Env(("API_URL", "https://v2.example.com")) }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("https://v2.example.com", updated.GetProperty("env_production").GetProperty("API_URL").GetString());
        Assert.Equal((HttpStatusCode.OK, "{\"API_URL\":\"https://v2.example.com\",\"ORVANO_ENVIRONMENT\":\"production\"}"),
            await client.SiteTextAsync("blog", "/__orvano/env.json"));
        var payload = Assert.Single(await SitePayloadsAsync(owner, project, "site.updated")).ToString();
        Assert.DoesNotContain("v2.example.com", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("api.example.com", string.Join(' ', await TenancyTestHelpers.ColumnAsync(owner,
            "SELECT diff::text FROM core.audit_events WHERE action LIKE 'site%'", Cancel)), StringComparison.Ordinal);

        // The same body again changes nothing and writes no event.
        await JsonAsync(await client.SendAsync(Sites(HttpMethod.Patch, "/blog", admin, project, new { env_production = Env(("API_URL", "https://v2.example.com")) }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Single(await SitePayloadsAsync(owner, project, "site.updated"));
    }

    [Theory]
    [InlineData("ORVANO_KEY", "x")]
    [InlineData("lower", "x")]
    [InlineData("1ABC", "x")]
    [InlineData("BIG", null)]
    public async Task A_broken_env_rule_answers_422_naming_the_name_never_the_value(string name, string? value)
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        var sent = value ?? new string('v', 4097);

        var problem = await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, project, new { name = "blog", env_preview = Env((name, sent)) }), Cancel),
            HttpStatusCode.UnprocessableEntity, "site.env_invalid");
        Assert.Contains(name, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        if (value is null)
        {
            Assert.DoesNotContain("vvvv", problem.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_value_that_is_not_a_string_is_a_validation_failure()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);

        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, project, new { name = "blog", env_preview = new Dictionary<string, object> { ["N"] = 1 } }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
    }
}
