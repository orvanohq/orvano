using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The automatic checks of spec 0083 (AC-6): a pending claim verified by the job, the recheck grace and the way back to pending.</summary>
public sealed class DomainCheckJobTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_job_verifies_a_pending_domain_as_system_and_records_a_miss_without_an_event()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Job", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive("job"), query: "?promote=true");
        var added = await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" });

        await host.RunDomainChecksAsync();
        var missed = await Get(client, admin, project);
        Assert.Equal("pending", missed.GetProperty("status").GetString());
        Assert.Equal("record_missing", missed.GetProperty("verification").GetProperty("result").GetString());
        Assert.NotEqual(JsonValueKind.Null, missed.GetProperty("verification").GetProperty("next_check_at").ValueKind);
        Assert.Equal(["domain.created"], await DomainOutboxAsync(owner, project));

        dns.PublishFor(added);
        await SetDomainAsync(owner, project, "shop.example.test", "next_check_at = now() - interval '1 second'");
        await host.RunDomainChecksAsync();
        Assert.Equal("verified", (await Get(client, admin, project)).GetProperty("status").GetString());
        Assert.Equal((HttpStatusCode.OK, "<html>job</html>"), await client.DomainTextAsync("shop.example.test"));
        Assert.Equal("system", await ScalarAsync<string>(owner, "SELECT actor_type FROM core.outbox_events WHERE type = 'domain.verified'", Cancel));
        Assert.Equal(["domain.created", "domain.verified"], await DomainAuditAsync(owner, project));
    }

    [Fact]
    public async Task A_pending_domain_past_its_window_is_not_checked_again()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Window", Cancel);
        await client.AddDomainAsync(admin, project, "old.example.test");
        await SetDomainAsync(owner, project, "old.example.test", "pending_since = now() - interval '49 hours'");

        await host.RunDomainChecksAsync();
        var old = await Get(client, admin, project, "old.example.test");
        Assert.Equal("record_missing", old.GetProperty("verification").GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, old.GetProperty("verification").GetProperty("next_check_at").ValueKind);
        var lookups = dns.Lookups;
        await host.RunDomainChecksAsync();
        Assert.Equal(lookups, dns.Lookups);
    }

    [Fact]
    public async Task A_verified_domain_keeps_routing_through_the_grace_then_goes_back_to_pending()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Grace", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive("grace"), query: "?promote=true");
        dns.PublishFor(await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" }));
        await client.VerifyDomainAsync(admin, project, "shop.example.test");
        dns.Remove("shop.example.test");

        await SetDomainAsync(owner, project, "shop.example.test", "next_check_at = now() - interval '1 second'");
        await host.RunDomainChecksAsync();
        var failing = await Get(client, admin, project);
        Assert.Equal("verified", failing.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, failing.GetProperty("verification").GetProperty("failing_since").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await client.DomainTextAsync("shop.example.test")).Status);

        dns.Fail("shop.example.test");
        await SetDomainAsync(owner, project, "shop.example.test",
            "next_check_at = now() - interval '1 second', failing_since = now() - interval '73 hours'");
        await host.RunDomainChecksAsync();
        Assert.Equal("verified", (await Get(client, admin, project)).GetProperty("status").GetString());

        dns.Fail("shop.example.test", failing: false);
        await SetDomainAsync(owner, project, "shop.example.test", "next_check_at = now() - interval '1 second'");
        await host.RunDomainChecksAsync();
        var lost = await Get(client, admin, project);
        Assert.Equal("pending", lost.GetProperty("status").GetString());
        Assert.False(lost.GetProperty("active").GetBoolean());
        Assert.Equal("site", lost.GetProperty("target").GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test")).Status);
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("shop.example.test"));
        Assert.Equal(["domain.created", "domain.verified", "domain.unverified"], await DomainOutboxAsync(owner, project));
        Assert.Contains("record_missing", await ScalarAsync<string>(owner,
            "SELECT payload::text FROM core.outbox_events WHERE type = 'domain.unverified'", Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_job_drops_a_slow_lookup_when_the_domain_was_checked_again_meanwhile()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Slow", Cancel);
        var added = await client.AddDomainAsync(admin, project, "shop.example.test");

        var hold = dns.HoldNext("shop.example.test");
        var run = host.RunDomainChecksAsync();
        await hold.Reached;
        dns.PublishFor(added);
        Assert.Equal("verified", (await client.VerifyDomainAsync(admin, project, "shop.example.test")).GetProperty("status").GetString());

        // Due again already, as a release makes a claimant.
        await SetDomainAsync(owner, project, "shop.example.test", "next_check_at = now() - interval '1 second'");
        hold.Release();
        await run;

        var after = await Get(client, admin, project);
        Assert.Equal("verified", after.GetProperty("status").GetString());
        Assert.Equal("verified", after.GetProperty("verification").GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("verification").GetProperty("failing_since").ValueKind);
    }

    private static async Task<JsonElement> Get(HttpClient client, TestSession admin, string project, string domain = "shop.example.test") =>
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/" + domain, admin, project), Cancel), HttpStatusCode.OK, Cancel);
}
