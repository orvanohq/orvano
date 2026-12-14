using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0076, AC-6 and AC-8: previews, promote, rollback, the deployment reads, and their events and audit rows.</summary>
public sealed class SitePointerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_preview_serves_its_own_files_and_production_follows_promote_and_rollback_at_once()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);

        var first = (await client.DeployAsync(admin, project, SpaArchive("one"))).GetProperty("id").GetString()!;
        var second = (await client.DeployAsync(admin, project, SpaArchive("two"))).GetProperty("id").GetString()!;
        Assert.Equal("<html>one</html>", (await client.SiteTextAsync(PreviewLabel(first))).Body);
        Assert.Equal("<html>two</html>", (await client.SiteTextAsync(PreviewLabel(second))).Body);

        // Warm the route cache with a miss, then promote: the next request already serves the new deployment.
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        var site = await client.PromoteAsync(admin, project, first);
        Assert.Equal(first, site.GetProperty("production_deployment_id").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, site.GetProperty("previous_production_deployment_id").ValueKind);
        Assert.Equal("<html>one</html>", (await client.SiteTextAsync("blog")).Body);

        site = await client.PromoteAsync(admin, project, second);
        Assert.Equal(second, site.GetProperty("production_deployment_id").GetString());
        Assert.Equal(first, site.GetProperty("previous_production_deployment_id").GetString());
        Assert.Equal("<html>two</html>", (await client.SiteTextAsync("blog")).Body);

        site = await client.RollbackAsync(admin, project);
        Assert.Equal(first, site.GetProperty("production_deployment_id").GetString());
        Assert.Equal(second, site.GetProperty("previous_production_deployment_id").GetString());
        Assert.Equal("<html>one</html>", (await client.SiteTextAsync("blog")).Body);

        site = await client.RollbackAsync(admin, project);
        Assert.Equal(second, site.GetProperty("production_deployment_id").GetString());
        Assert.Equal("<html>two</html>", (await client.SiteTextAsync("blog")).Body);

        // Promoting the production deployment again changes nothing and writes no event.
        await client.PromoteAsync(admin, project, second);

        var deployments = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, "/blog/deployments", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([second, first], deployments.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        Assert.Equal([true, false], deployments.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("production").GetBoolean()));
        var one = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, $"/blog/deployments/{first}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("account", one.GetProperty("created_by").GetProperty("type").GetString());
        Assert.Equal("zip", one.GetProperty("archive_format").GetString());

        Assert.Equal(["site.created", "site_deployment.created", "site_deployment.created", "site.promoted", "site.promoted", "site.rolled_back", "site.rolled_back"],
            await SiteOutboxAsync(owner, project));
        Assert.Equal(7, (await SiteAuditAsync(owner, project)).Count);
        var promoted = (await SitePayloadsAsync(owner, project, "site.promoted"))[1];
        Assert.Equal(second, promoted.GetProperty("production_deployment_id").GetString());
        Assert.Equal(first, promoted.GetProperty("previous_production_deployment_id").GetString());
    }

    [Fact]
    public async Task Upload_with_promote_sends_it_to_production_in_one_step()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);

        var deployment = await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true");
        Assert.True(deployment.GetProperty("production").GetBoolean());
        Assert.Equal(["site.created", "site_deployment.created", "site.promoted"], await SiteOutboxAsync(owner, project));
    }

    [Fact]
    public async Task Rollback_with_nothing_to_go_back_to_and_a_foreign_deployment_are_refused()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.CreateSiteAsync(admin, project, "other");
        var mine = (await client.DeployAsync(admin, project, SpaArchive(), query: "?promote=true")).GetProperty("id").GetString()!;
        var theirs = (await client.DeployAsync(admin, project, SpaArchive(), "other")).GetProperty("id").GetString()!;

        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "/blog/rollback", admin, project), Cancel), HttpStatusCode.Conflict, "site.no_previous_deployment");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/blog/deployments/{theirs}/promote", admin, project), Cancel), HttpStatusCode.NotFound,
            "site_deployment.not_found");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Get, $"/blog/deployments/{theirs}", admin, project), Cancel), HttpStatusCode.NotFound,
            "site_deployment.not_found");
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Get, "/blog/deployments/bld_01jf0000000000000000000000", admin, project), Cancel),
            HttpStatusCode.BadRequest, "id.wrong_type");
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync(PreviewLabel(theirs))).Status);
        Assert.Equal(HttpStatusCode.OK, (await client.SiteTextAsync(PreviewLabel(mine))).Status);
    }

    [Fact]
    public async Task A_dry_run_promote_answers_the_site_it_would_make_and_moves_nothing()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sites", Cancel);
        await client.CreateSiteAsync(admin, project);
        var deployment = (await client.DeployAsync(admin, project, SpaArchive())).GetProperty("id").GetString()!;

        var request = Sites(HttpMethod.Post, $"/blog/deployments/{deployment}/promote", admin, project);
        request.Headers.Add("Orvano-Dry-Run", "true");
        var dry = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dry.GetProperty("dry_run").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteTextAsync("blog")).Status);
        Assert.DoesNotContain("site.promoted", await SiteOutboxAsync(owner, project));
    }
}
