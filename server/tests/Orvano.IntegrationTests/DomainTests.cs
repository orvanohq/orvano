using System.Net;
using System.Text.Json;
using Npgsql;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The domain endpoints of spec 0083 (AC-1 to AC-5, AC-17): refusals, the limit, reads, changes, dry runs and the verify rules.</summary>
public sealed class DomainTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Add_refuses_bad_reserved_repeated_and_unknown_targets_and_stops_at_the_limit()
    {
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, new FakeDomainDns(),
            new Dictionary<string, string> { ["Sites:Domains:MaxPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Refusals", Cancel);
        await client.CreateSiteAsync(admin, project);

        async Task<JsonElement> Refused(object body, HttpStatusCode status, string code) =>
            await ProblemAsync(await client.SendAsync(Domains(HttpMethod.Post, "", admin, project, body), Cancel), status, code);

        await Refused(new { domain = "10.0.0.1" }, HttpStatusCode.UnprocessableEntity, "domain.invalid");
        await Refused(new { domain = "*.example.com" }, HttpStatusCode.UnprocessableEntity, "domain.invalid");
        await Refused(new { domain = "orvano.test" }, HttpStatusCode.UnprocessableEntity, "domain.reserved");
        await Refused(new { domain = "blog.sites.test.localhost" }, HttpStatusCode.UnprocessableEntity, "domain.reserved");
        await Refused(new { domain = "a.example.test", target = new { site = "missing" } }, HttpStatusCode.UnprocessableEntity, "domain.target_not_found");
        await Refused(new { domain = "a.example.test", target = new { function = "missing" } }, HttpStatusCode.UnprocessableEntity, "domain.target_not_found");
        await Refused(new { domain = "a.example.test", target = new { site = "blog", deployment_id = Orvano.Wire.Ids.SiteDeploymentId.New().ToString() } },
            HttpStatusCode.UnprocessableEntity, "domain.target_not_found");
        await Refused(new { domain = "a.example.test", target = new { site = "blog", function = "f" } }, HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(new { domain = "a.example.test", target = new { } }, HttpStatusCode.BadRequest, "request.validation_failed");

        var first = await client.AddDomainAsync(admin, project, "a.example.test");
        Assert.Equal(JsonValueKind.Null, first.GetProperty("target").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("verification").GetProperty("checked_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("verification").GetProperty("result").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("verified_at").ValueKind);
        Assert.Matches("^orvano-verify=[0-9a-hjkmnp-tv-z]{32}$", first.GetProperty("verification").GetProperty("record_value").GetString());
        await Refused(new { domain = "A.Example.Test." }, HttpStatusCode.Conflict, "domain.already_added");
        await client.AddDomainAsync(admin, project, "b.example.test");
        await Refused(new { domain = "c.example.test" }, HttpStatusCode.Conflict, "domain.limit_reached");

        Assert.Equal(["domain.created", "domain.created"], await DomainOutboxAsync(owner, project));
        var payload = await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'domain.created' LIMIT 1", Cancel);
        Assert.DoesNotContain(first.GetProperty("verification").GetProperty("record_value").GetString()!["orvano-verify=".Length..], payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_pages_by_name_get_normalizes_and_another_project_sees_nothing()
    {
        var (host, _, admin) = await StartWithDomainsAsync(postgres, new FakeDomainDns());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Lists", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        foreach (var name in new[] { "c.example.test", "a.example.test", "b.example.test" })
        {
            await client.AddDomainAsync(admin, project, name);
        }

        var page = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "?limit=2", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["a.example.test", "b.example.test"], page.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("domain").GetString()));
        var after = page.GetProperty("next_cursor").GetString();
        var rest = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, $"?limit=2&cursor={Uri.EscapeDataString(after!)}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["c.example.test"], rest.GetProperty("data").EnumerateArray().Select(d => d.GetProperty("domain").GetString()));

        var got = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/B.Example.Test.", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("b.example.test", got.GetProperty("domain").GetString());
        await ProblemAsync(await client.SendAsync(Domains(HttpMethod.Get, "/b.example.test", admin, other), Cancel), HttpStatusCode.NotFound, "domain.not_found");
        var empty = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "", admin, other), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, empty.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task Update_attaches_and_detaches_with_one_event_per_real_change_and_delete_ends_routing()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Changes", Cancel);
        await client.CreateSiteAsync(admin, project);
        var v1 = await client.DeployAsync(admin, project, SpaArchive("one"), query: "?promote=true");
        await client.DeployAsync(admin, project, SpaArchive("two"), query: "?promote=true");
        var added = await client.AddDomainAsync(admin, project, "shop.example.test");
        dns.PublishFor(added);
        await host.ExpireVerifyCooldownAsync(owner, project);
        Assert.False((await client.VerifyDomainAsync(admin, project, "shop.example.test")).GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test")).Status);

        async Task<JsonElement> Patch(object body) =>
            await JsonAsync(await client.SendAsync(Domains(HttpMethod.Patch, "/shop.example.test", admin, project, body), Cancel), HttpStatusCode.OK, Cancel);

        await ProblemAsync(await client.SendAsync(Domains(HttpMethod.Patch, "/shop.example.test", admin, project, new { }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        var production = await Patch(new { target = new { site = "blog" } });
        Assert.True(production.GetProperty("active").GetBoolean());
        Assert.Equal("site", production.GetProperty("target").GetProperty("kind").GetString());
        Assert.Equal((HttpStatusCode.OK, "<html>two</html>"), await client.DomainTextAsync("shop.example.test"));
        await Patch(new { target = new { site = "blog" } });

        var pinned = await Patch(new { target = new { site = "blog", deployment_id = v1.GetProperty("id").GetString() } });
        Assert.Equal(v1.GetProperty("id").GetString(), pinned.GetProperty("target").GetProperty("deployment_id").GetString());
        using (var response = await client.SendAsync(OnDomain(HttpMethod.Get, "shop.example.test"), Cancel))
        {
            Assert.Equal("<html>one</html>", await response.Content.ReadAsStringAsync(Cancel));
            Assert.Equal("noindex", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
        }

        var detached = await Patch(new { target = (object?)null });
        Assert.Equal(JsonValueKind.Null, detached.GetProperty("target").ValueKind);
        Assert.False(detached.GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test")).Status);
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("shop.example.test"));

        await Patch(new { target = new { site = "blog" } });
        using (var deleted = await client.SendAsync(Domains(HttpMethod.Delete, "/shop.example.test", admin, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.DomainTextAsync("shop.example.test")).Status);
        Assert.Equal(HttpStatusCode.NotFound, await client.AskAsync("shop.example.test"));
        await ProblemAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, project), Cancel), HttpStatusCode.NotFound, "domain.not_found");
        Assert.Equal(["domain.created", "domain.verified", "domain.updated", "domain.updated", "domain.updated", "domain.updated", "domain.deleted"],
            await DomainOutboxAsync(owner, project));
    }

    [Fact]
    public async Task A_site_delete_detaches_its_domains_with_an_event()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Detach", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive("x"), query: "?promote=true");
        await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" });

        using (var deleted = await client.SendAsync(Sites(HttpMethod.Delete, "/blog", admin, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        var domain = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, domain.GetProperty("target").ValueKind);
        Assert.Equal(["domain.created", "domain.updated"], await DomainOutboxAsync(owner, project));
    }

    [Fact]
    public async Task A_dry_run_writes_nothing_and_a_dry_verify_does_no_lookup()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Dry", Cancel);

        var create = Domains(HttpMethod.Post, "", admin, project, new { domain = "dry.example.test" });
        create.Headers.Add("Orvano-Dry-Run", "true");
        var answer = await JsonAsync(await client.SendAsync(create, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(answer.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, answer.GetProperty("status").GetInt32());
        Assert.Equal("dry.example.test", answer.GetProperty("result").GetProperty("domain").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.domains", Cancel));

        await client.AddDomainAsync(admin, project, "real.example.test");
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, "/real.example.test/verify", null),
                     (HttpMethod.Patch, "/real.example.test", new { target = (object?)null }),
                     (HttpMethod.Delete, "/real.example.test", null),
                 })
        {
            var request = Domains(method, path, admin, project, body);
            request.Headers.Add("Orvano-Dry-Run", "true");
            using var response = await client.SendAsync(request, Cancel);
            Assert.True(response.IsSuccessStatusCode, $"{method} {path} answered {response.StatusCode}");
        }

        Assert.Equal(0, dns.Lookups);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM sites.domains WHERE checked_at IS NULL", Cancel));
        Assert.Equal(["domain.created"], await DomainOutboxAsync(owner, project));
    }

    [Fact]
    public async Task A_second_verify_within_the_cooldown_answers_429_with_retry_after()
    {
        var dns = new FakeDomainDns();
        var (host, _, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Cooldown", Cancel);
        await client.AddDomainAsync(admin, project, "shop.example.test");
        dns.Fail("shop.example.test");

        var failed = await client.VerifyDomainAsync(admin, project, "shop.example.test");
        Assert.Equal("dns_error", failed.GetProperty("verification").GetProperty("result").GetString());
        using var again = await client.SendAsync(Domains(HttpMethod.Post, "/shop.example.test/verify", admin, project), Cancel);
        Assert.Equal((HttpStatusCode)429, again.StatusCode);
        Assert.InRange(int.Parse(again.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture), 1, 10);
        await ProblemAsync(again, (HttpStatusCode)429, "domain.verify_too_soon");
        Assert.Equal(1, dns.Lookups);
    }

    [Fact]
    public async Task A_second_project_with_the_record_takes_the_name_once_the_holder_lost_it()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var first = await client.CreateProjectIdAsync(admin, "First", Cancel);
        var second = await client.CreateProjectIdAsync(admin, "Second", Cancel);
        foreach (var (project, site) in new[] { (first, "first"), (second, "second") })
        {
            await client.CreateSiteAsync(admin, project, site);
            await client.DeployAsync(admin, project, SpaArchive(site), site, query: "?promote=true");
        }

        dns.PublishFor(await client.AddDomainAsync(admin, first, "shop.example.test", new { site = "first" }));
        Assert.Equal("verified", (await client.VerifyDomainAsync(admin, first, "shop.example.test")).GetProperty("status").GetString());
        Assert.Equal((HttpStatusCode.OK, "<html>first</html>"), await client.DomainTextAsync("shop.example.test"));

        // A second project may add the name while it is held, and its claim says only held_elsewhere.
        var claim = await client.AddDomainAsync(admin, second, "shop.example.test", new { site = "second" });
        dns.PublishFor(claim);
        var held = await client.VerifyDomainAsync(admin, second, "shop.example.test");
        Assert.Equal("pending", held.GetProperty("status").GetString());
        Assert.Equal("held_elsewhere", held.GetProperty("verification").GetProperty("result").GetString());

        // The release finds the holder's record gone (the DNS now names the claimant's token): the holder goes back to pending
        // with no grace, and the next check verifies the claimant in its own project.
        await host.RunDueJobsAsync();
        var lost = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, first), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("pending", lost.GetProperty("status").GetString());
        await host.RunDomainChecksAsync();
        var won = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, second), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("verified", won.GetProperty("status").GetString());
        Assert.Equal((HttpStatusCode.OK, "<html>second</html>"), await client.DomainTextAsync("shop.example.test"));

        Assert.Equal(["domain.created", "domain.verified", "domain.unverified"], await DomainOutboxAsync(owner, first));
        Assert.Contains("claimed_elsewhere", await ScalarAsync<string>(owner,
            "SELECT payload::text FROM core.outbox_events WHERE type = 'domain.unverified'", Cancel), StringComparison.Ordinal);
        Assert.Equal(["domain.created", "domain.verified"], await DomainOutboxAsync(owner, second));
        Assert.Equal(["system"], await ColumnAsync(owner,
            "SELECT DISTINCT actor_type FROM core.outbox_events WHERE type IN ('domain.unverified') OR (type = 'domain.verified' AND project_id = $1)", Cancel,
            Orvano.Wire.Ids.ProjectId.Parse(second, null).Value));
    }

    [Fact]
    public async Task A_release_leaves_a_holder_whose_record_is_still_there()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var first = await client.CreateProjectIdAsync(admin, "Holder", Cancel);
        var second = await client.CreateProjectIdAsync(admin, "Claimant", Cancel);
        var holder = await client.AddDomainAsync(admin, first, "shop.example.test");
        dns.PublishFor(holder);
        await client.VerifyDomainAsync(admin, first, "shop.example.test");

        await client.AddDomainAsync(admin, second, "shop.example.test");
        await client.VerifyDomainAsync(admin, second, "shop.example.test");
        await host.RunDueJobsAsync();
        Assert.Equal("verified", (await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, first), Cancel),
            HttpStatusCode.OK, Cancel)).GetProperty("status").GetString());
        Assert.Equal(["domain.created", "domain.verified"], await DomainOutboxAsync(owner, first));
    }

    [Fact]
    public async Task A_slow_lookup_never_undoes_a_newer_check()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Slow", Cancel);
        var added = await client.AddDomainAsync(admin, project, "shop.example.test");

        // The first verify asks before the record is there, and its answer comes back after a second verify found the record.
        var hold = dns.HoldNext("shop.example.test");
        var slow = client.VerifyDomainAsync(admin, project, "shop.example.test");
        await hold.Reached;
        dns.PublishFor(added);
        Assert.Equal("verified", (await client.VerifyDomainAsync(admin, project, "shop.example.test")).GetProperty("status").GetString());
        hold.Release();

        var late = await slow;
        Assert.Equal("verified", late.GetProperty("status").GetString());
        Assert.Equal("verified", late.GetProperty("verification").GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, late.GetProperty("verification").GetProperty("failing_since").ValueKind);
        var now = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("verified", now.GetProperty("verification").GetProperty("result").GetString());
        Assert.Equal(["domain.created", "domain.verified"], await DomainOutboxAsync(owner, project));
    }

    [Fact]
    public async Task A_release_whose_lookup_is_older_than_the_holders_last_check_changes_nothing()
    {
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns);
        await using var _h = host;
        using var client = host.Client();
        var first = await client.CreateProjectIdAsync(admin, "First", Cancel);
        var second = await client.CreateProjectIdAsync(admin, "Second", Cancel);
        var holder = await client.AddDomainAsync(admin, first, "shop.example.test");
        dns.PublishFor(holder);
        await client.VerifyDomainAsync(admin, first, "shop.example.test");
        dns.PublishFor(await client.AddDomainAsync(admin, second, "shop.example.test"));
        Assert.Equal("held_elsewhere", (await client.VerifyDomainAsync(admin, second, "shop.example.test"))
            .GetProperty("verification").GetProperty("result").GetString());

        // The release misses the holder's record, which is back and checked again before the answer arrives.
        var hold = dns.HoldNext("shop.example.test");
        var release = host.RunDueJobsAsync();
        await hold.Reached;
        dns.PublishFor(holder);
        await host.ExpireVerifyCooldownAsync(owner, first);
        Assert.Equal("verified", (await client.VerifyDomainAsync(admin, first, "shop.example.test")).GetProperty("verification").GetProperty("result").GetString());
        hold.Release();
        await release;

        var after = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/shop.example.test", admin, first), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("verified", after.GetProperty("status").GetString());
        Assert.Equal(["domain.created", "domain.verified"], await DomainOutboxAsync(owner, first));
    }

    [Fact]
    public async Task An_attach_waits_for_its_site_before_it_locks_the_domain_as_a_site_delete_does()
    {
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, new FakeDomainDns());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Order", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.AddDomainAsync(admin, project, "shop.example.test");

        var superuser = postgres.SuperuserFor(owner);
        await using var delete = new NpgsqlConnection(superuser);
        await delete.OpenAsync(Cancel);
        await using var transaction = await delete.BeginTransactionAsync(Cancel);
        await using (var site = new NpgsqlCommand("SELECT id FROM sites.sites WHERE name = 'blog' FOR UPDATE", delete, transaction))
        {
            Assert.NotNull(await site.ExecuteScalarAsync(Cancel));
        }

        var attach = client.SendAsync(Domains(HttpMethod.Patch, "/shop.example.test", admin, project, new { target = new { site = "blog" } }), Cancel);
        for (var i = 0; await ScalarAsync<long>(superuser,
            "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", Cancel) == 0; i++)
        {
            Assert.True(i < 400, "The attach never waited on the site row.");
            await Task.Delay(25, Cancel);
        }

        // A site delete holds the site and takes its domains next: the waiting attach must not hold one already.
        await using (var domain = new NpgsqlCommand("SELECT id FROM sites.domains WHERE domain = 'shop.example.test' FOR UPDATE NOWAIT", delete, transaction))
        {
            Assert.NotNull(await domain.ExecuteScalarAsync(Cancel));
        }

        await transaction.CommitAsync(Cancel);
        var attached = await JsonAsync(await attach, HttpStatusCode.OK, Cancel);
        Assert.Equal("blog", attached.GetProperty("target").GetProperty("site").GetString());
    }

    [Fact]
    public async Task A_name_whose_txt_record_name_would_not_fit_dns_is_refused_and_one_added_before_can_still_be_deleted()
    {
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, new FakeDomainDns());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Long", Cancel);
        var label = new string('a', 59);
        var tooLong = $"{label}.{label}.{label}.{new string('b', 43)}.example.test";
        var longest = $"{label}.{label}.{label}.{new string('b', 42)}.example.test";
        Assert.Equal((236, 235), (tooLong.Length, longest.Length));

        var refused = await ProblemAsync(await client.SendAsync(Domains(HttpMethod.Post, "", admin, project, new { domain = tooLong }), Cancel),
            HttpStatusCode.UnprocessableEntity, "domain.invalid");
        Assert.Contains("235", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var added = await client.AddDomainAsync(admin, project, longest);
        Assert.Equal(253, added.GetProperty("verification").GetProperty("record_name").GetString()!.Length);

        // A name an older version took stays readable and deletable.
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE sites.domains SET domain = $1", Cancel, tooLong);
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/" + tooLong, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        using var deleted = await client.SendAsync(Domains(HttpMethod.Delete, "/" + tooLong, admin, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }
}
