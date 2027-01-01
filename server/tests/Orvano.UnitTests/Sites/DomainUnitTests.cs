using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Domains;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests.Sites;

/// <summary>The pure parts of spec 0083: names (AC-1), the TXT match (AC-7), the check state machine (AC-5, AC-6) and the domain answer rules (AC-10).</summary>
public sealed class DomainUnitTests
{
    private static readonly InstanceHosts Hosts = new("orvano.example.com", "console.example.com", "sites.example.com", "edge.example.com");

    [Theory]
    [InlineData("shop.example.com", "shop.example.com")]
    [InlineData("Shop.Example.COM.", "shop.example.com")]
    [InlineData("  www.shop.io ", "www.shop.io")]
    [InlineData("bücher.de", "xn--bcher-kva.de")]
    [InlineData("a-b.c-d.net", "a-b.c-d.net")]
    [InlineData("example.com", "example.com")]
    public void A_public_host_name_is_accepted_in_its_ascii_form(string value, string expected)
    {
        Assert.True(DomainNames.TryNormalize(value, false, out var name, out var reason), reason);
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("com")]
    [InlineData("*.example.com")]
    [InlineData("10.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("::1")]
    [InlineData("-shop.example.com")]
    [InlineData("shop-.example.com")]
    [InlineData("shop..example.com")]
    [InlineData("shop_x.example.com")]
    [InlineData("https://shop.example.com")]
    [InlineData("shop.example.com:443")]
    [InlineData("shop.example.com/path")]
    [InlineData("shop.123")]
    [InlineData("127.1")]
    [InlineData("999.1.1.1")]
    [InlineData("shop.local")]
    [InlineData("shop.test")]
    [InlineData("shop.example")]
    [InlineData("shop.internal")]
    [InlineData("router.home.arpa")]
    [InlineData("x.onion")]
    [InlineData("x.alt")]
    [InlineData("x.invalid")]
    [InlineData("x.localhost")]
    public void A_name_that_is_not_a_public_host_name_is_refused_with_a_reason(string value)
    {
        Assert.False(DomainNames.TryNormalize(value, false, out _, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void A_name_too_long_or_with_a_label_too_long_is_refused()
    {
        Assert.False(DomainNames.TryNormalize(new string('a', 64) + ".com", false, out _, out _));
        var long254 = string.Join('.', Enumerable.Repeat(new string('a', 62), 4)) + ".com";
        Assert.True(long254.Length > 253);
        Assert.False(DomainNames.TryNormalize(long254, false, out _, out _));
    }

    [Fact]
    public void Special_use_names_pass_only_with_allow_local_names()
    {
        Assert.True(DomainNames.TryNormalize("shop.example.test", true, out var name, out _));
        Assert.Equal("shop.example.test", name);
        Assert.False(DomainNames.TryNormalize("localhost", true, out _, out _));
        Assert.False(DomainNames.TryNormalize("10.0.0.1", true, out _, out _));
    }

    [Theory]
    [InlineData("orvano.example.com", true)]
    [InlineData("sites.example.com", true)]
    [InlineData("blog.sites.example.com", true)]
    [InlineData("a.b.sites.example.com", true)]
    [InlineData("edge.example.com", true)]
    [InlineData("console.example.com", true)]
    [InlineData("example.com", false)]
    [InlineData("shop.example.com", false)]
    [InlineData("xsites.example.com", false)]
    [InlineData("www.orvano.example.com", false)]
    public void The_instance_hosts_and_every_name_under_the_sites_host_are_reserved(string name, bool reserved) =>
        Assert.Equal(reserved, DomainNames.IsReserved(name, Hosts));

    [Theory]
    [InlineData("Shop.Example.com", "shop.example.com")]
    [InlineData("shop.example.com:8443", "shop.example.com")]
    [InlineData("shop.example.com.", "shop.example.com")]
    [InlineData("[::1]:80", null)]
    [InlineData("bücher.de", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_host_header_is_compared_without_port_trailing_dot_or_case(string? header, string? expected) =>
        Assert.Equal(expected, DomainNames.HostOf(header));

    [Fact]
    public void A_token_is_32_crockford_characters_and_never_repeats()
    {
        var tokens = Enumerable.Range(0, 200).Select(_ => DomainTokens.New()).ToList();
        Assert.All(tokens, t => Assert.Matches("^[0-9a-hjkmnp-tv-z]{32}$", t));
        Assert.Equal(tokens.Count, tokens.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("_orvano-challenge.shop.example.com", DomainTokens.RecordName("shop.example.com"));
        Assert.Equal("orvano-verify=" + tokens[0], DomainTokens.RecordValue(tokens[0]));
    }

    [Fact]
    public void The_txt_match_joins_a_record_s_strings_and_bounds_what_it_reads()
    {
        const string Expected = "orvano-verify=abc";
        Assert.Equal(DnsAnswer.Present, DomainDns.Match([["other"], ["orvano-verify=", "abc"]], Expected));
        Assert.Equal(DnsAnswer.Missing, DomainDns.Match([["orvano-verify=abd"]], Expected));
        Assert.Equal(DnsAnswer.Missing, DomainDns.Match([], Expected));
        Assert.Equal(DnsAnswer.Missing, DomainDns.Match([["ORVANO-VERIFY=abc"]], Expected));
        Assert.Equal(DnsAnswer.Error, DomainDns.Match([.. Enumerable.Range(0, 65).Select(_ => (IReadOnlyCollection<string>)["x"])], Expected));
        Assert.Equal(DnsAnswer.Error, DomainDns.Match([[new string('x', 1025)]], Expected));
    }

    [Theory]
    [InlineData("1.1.1.1,9.9.9.9", 2)]
    [InlineData("1.1.1.1:5353, [2606:4700::1111]:53, dns.example.net", 3)]
    [InlineData("", 0)]
    public void Dns_servers_parse_addresses_names_and_ports(string value, int count)
    {
        Assert.True(DnsServers.TryParse(value, out var servers, out var bad), bad);
        Assert.Equal(count, servers!.Count);
    }

    [Theory]
    [InlineData("1.1.1.1:0")]
    [InlineData("1.1.1.1:70000")]
    [InlineData("not a host")]
    public void A_bad_dns_server_is_named(string value)
    {
        Assert.False(DnsServers.TryParse(value, out _, out var bad));
        Assert.NotNull(bad);
    }

    private static readonly SiteDomainOptions Settings = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static DomainRow Row(string status, DateTimeOffset? failingSince = null, DateTimeOffset? pendingSince = null) =>
        new(DomainId.New(), ProjectId.New(), "shop.example.com", status, DomainTokens.New(), SiteId.New(), "blog", null, null, pendingSince ?? Now.AddHours(-1),
            status == DomainRow.Verified ? Now.AddDays(-3) : null, null, failingSince, Now, null, Now.AddDays(-5), Now.AddDays(-3));

    [Fact]
    public void A_pending_domain_with_its_record_is_verified_and_rechecked_in_a_day()
    {
        var step = DomainCheckRules.Apply(Row(DomainRow.Pending), DnsAnswer.Present, false, Now, Settings);
        Assert.Same(DomainChanged.Verified, step.Event);
        Assert.Equal(DomainRow.Verified, step.After.Status);
        Assert.Equal(Now, step.After.VerifiedAt);
        Assert.Equal(Now.AddHours(24), step.After.NextCheckAt);
        Assert.Equal("verified", step.After.CheckResult);
        Assert.Equal(Now, step.After.UpdatedAt);
    }

    [Fact]
    public void A_pending_claim_held_elsewhere_stays_pending_with_no_event()
    {
        var step = DomainCheckRules.Apply(Row(DomainRow.Pending), DnsAnswer.Present, true, Now, Settings);
        Assert.Null(step.Event);
        Assert.Equal(DomainRow.Pending, step.After.Status);
        Assert.Equal("held_elsewhere", step.After.CheckResult);
        Assert.Equal(Now.AddMinutes(15), step.After.NextCheckAt);
    }

    [Fact]
    public void A_pending_domain_is_checked_every_15_minutes_for_48_hours_then_only_by_verify()
    {
        var young = DomainCheckRules.Apply(Row(DomainRow.Pending, pendingSince: Now.AddHours(-1)), DnsAnswer.Missing, false, Now, Settings);
        Assert.Equal(Now.AddMinutes(15), young.After.NextCheckAt);
        Assert.Equal("record_missing", young.After.CheckResult);
        Assert.Null(young.Event);

        var old = DomainCheckRules.Apply(Row(DomainRow.Pending, pendingSince: Now.AddHours(-48)), DnsAnswer.Missing, false, Now, Settings);
        Assert.Null(old.After.NextCheckAt);
        var failed = DomainCheckRules.Apply(Row(DomainRow.Pending), DnsAnswer.Error, false, Now, Settings);
        Assert.Equal("dns_error", failed.After.CheckResult);
        Assert.Equal(DomainRow.Pending, failed.After.Status);
    }

    [Fact]
    public void A_verified_domain_keeps_routing_through_the_grace_then_goes_back_to_pending()
    {
        var first = DomainCheckRules.Apply(Row(DomainRow.Verified), DnsAnswer.Missing, false, Now, Settings);
        Assert.Null(first.Event);
        Assert.Equal(DomainRow.Verified, first.After.Status);
        Assert.Equal(Now, first.After.FailingSince);
        Assert.Equal(Now.AddHours(1), first.After.NextCheckAt);

        var within = DomainCheckRules.Apply(Row(DomainRow.Verified, failingSince: Now.AddHours(-71)), DnsAnswer.Missing, false, Now, Settings);
        Assert.Equal(DomainRow.Verified, within.After.Status);
        Assert.Equal(Now.AddHours(-71), within.After.FailingSince);

        var past = DomainCheckRules.Apply(Row(DomainRow.Verified, failingSince: Now.AddHours(-72)), DnsAnswer.Missing, false, Now, Settings);
        Assert.Same(DomainChanged.Unverified, past.Event);
        Assert.Equal("record_missing", past.Reason);
        Assert.Equal(DomainRow.Pending, past.After.Status);
        Assert.Equal(Now, past.After.PendingSince);
        Assert.Null(past.After.FailingSince);
        Assert.Equal(Now.AddMinutes(15), past.After.NextCheckAt);
    }

    [Fact]
    public void A_verified_domain_back_in_dns_clears_its_failure_and_a_dns_error_changes_nothing()
    {
        var back = DomainCheckRules.Apply(Row(DomainRow.Verified, failingSince: Now.AddHours(-5)), DnsAnswer.Present, false, Now, Settings);
        Assert.Null(back.Event);
        Assert.Null(back.After.FailingSince);
        Assert.Equal(Now.AddHours(24), back.After.NextCheckAt);

        var error = DomainCheckRules.Apply(Row(DomainRow.Verified, failingSince: Now.AddHours(-80)), DnsAnswer.Error, false, Now, Settings);
        Assert.Null(error.Event);
        Assert.Equal(DomainRow.Verified, error.After.Status);
        Assert.Equal(Now.AddHours(-80), error.After.FailingSince);
        Assert.Equal(Now.AddHours(1), error.After.NextCheckAt);
    }

    [Fact]
    public void The_domain_answer_keeps_cookies_security_and_cors_headers_that_the_fn_answer_drops()
    {
        var headers = new Dictionary<string, string>
        {
            ["Set-Cookie"] = "a=1; Path=/; Expires=Wed, 21 Oct 2026 07:28:00 GMT\nb=2; HttpOnly",
            ["Content-Security-Policy"] = "default-src 'self'",
            ["Strict-Transport-Security"] = "max-age=63072000",
            ["Access-Control-Allow-Origin"] = "https://app.example.com",
            ["Access-Control-Allow-Credentials"] = "true",
            ["X-Content-Type-Options"] = "sniff",
            ["Content-Type"] = "text/html",
            ["Server"] = "secret",
        };

        var fn = CallAnswers.Headers(headers, []);
        Assert.Equal(["Content-Type"], fn.Keys.Order());

        var domain = CallAnswers.Headers(headers, [], onDomain: true);
        Assert.DoesNotContain("X-Content-Type-Options", domain.Keys);
        Assert.DoesNotContain("Server", domain.Keys);
        Assert.Contains("Strict-Transport-Security", domain.Keys);
        Assert.Contains("Access-Control-Allow-Credentials", domain.Keys);
        Assert.Equal(["a=1; Path=/; Expires=Wed, 21 Oct 2026 07:28:00 GMT", "b=2; HttpOnly"], CallAnswers.WireValues("Set-Cookie", domain["Set-Cookie"]));
        Assert.Equal(["text/html"], CallAnswers.WireValues("Content-Type", "text/html"));
        Assert.Equal([("X-Content-Type-Options", "nosniff")], CallAnswers.DomainFixed);
    }

    [Fact]
    public void The_cookie_header_reaches_a_function_only_on_its_domain()
    {
        var sent = new[] { new KeyValuePair<string, IReadOnlyList<string>>("Cookie", ["a=1", "b=2"]), new("Accept", ["*/*"]) };
        var (fn, _) = CallHeaders.Forwarded(sent, false, 64, 16384, validate: true);
        Assert.False(fn!.ContainsKey("Cookie"));
        var (domain, _) = CallHeaders.Forwarded(sent, false, 64, 16384, validate: true, keepCookie: true);
        Assert.Equal("a=1; b=2", domain!["Cookie"]);
    }
}
