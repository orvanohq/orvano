using System.Net;
using System.Net.Sockets;
using System.Text;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Endpoints;

namespace Orvano.UnitTests;

/// <summary>Spec 0057: the outbound guard, the URL rules, event patterns and the signature (AC-3, AC-6 to AC-8, AC-13).</summary>
public sealed class WebhookUnitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly OutboundAddressRule Strict = OutboundAddressRule.Strict;

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.1.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::127.0.0.1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("100::1")]
    [InlineData("2001::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:1f:ffff::1")]
    [InlineData("2001:1::4")]
    [InlineData("2001:2:1::1")]
    [InlineData("2001:4:111::1")]
    [InlineData("2001:4:113::1")]
    [InlineData("2001:40::1")]
    [InlineData("2001:100::1")]
    [InlineData("2001:1ff:ffff::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::")]
    [InlineData("fc00::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("3fff::1")]
    public void A_private_loopback_link_local_or_reserved_address_is_refused(string address) =>
        Assert.False(Strict.IsAllowed(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2001:1::1")]
    [InlineData("2001:1::3")]
    [InlineData("2001:3::1")]
    [InlineData("2001:4:112::1")]
    [InlineData("2001:20::1")]
    [InlineData("2001:30::1")]
    [InlineData("2001:200::1")]
    public void A_public_address_is_allowed(string address) =>
        Assert.True(Strict.IsAllowed(IPAddress.Parse(address)));

    [Fact]
    public void An_allow_range_lifts_its_range_and_own_addresses_but_never_the_metadata_addresses()
    {
        var rule = new OutboundAddressRule(OutboundAddressRule.ParseRanges("10.20.0.0/16, 169.254.0.0/16,fd00::/8,100.64.0.0/10"), [IPAddress.Parse("10.20.0.5"), IPAddress.Parse("8.8.4.4")]);
        Assert.True(rule.IsAllowed(IPAddress.Parse("10.20.1.1")));
        Assert.True(rule.IsAllowed(IPAddress.Parse("::ffff:10.20.1.1")));
        Assert.True(rule.IsAllowed(IPAddress.Parse("10.20.0.5")), "An allowed range covers an own address.");
        Assert.False(rule.IsAllowed(IPAddress.Parse("10.21.0.1")));
        Assert.True(rule.IsAllowed(IPAddress.Parse("169.254.1.1")));
        Assert.False(rule.IsAllowed(IPAddress.Parse("169.254.169.254")));
        Assert.False(rule.IsAllowed(IPAddress.Parse("::ffff:169.254.169.254")));
        Assert.False(rule.IsAllowed(IPAddress.Parse("64:ff9b::a9fe:a9fe")));
        Assert.False(rule.IsAllowed(IPAddress.Parse("fd00:ec2::254")));
        Assert.False(rule.IsAllowed(IPAddress.Parse("100.100.100.200")));
        foreach (var other in new[] { "169.254.170.2", "169.254.170.23", "::ffff:169.254.170.2", "fd00:ec2::23", "fd20:ce::254" })
        {
            Assert.False(rule.IsAllowed(IPAddress.Parse(other)), other);
        }

        Assert.False(rule.IsAllowed(IPAddress.Parse("8.8.4.4")), "An own public address stays refused.");
        Assert.Equal(["169.254.0.0/16", "fd00::/8"], rule.SensitiveAllowances().Select(n => n.ToString()));
    }

    [Theory]
    [InlineData("10.0.0.0/33")]
    [InlineData("nonsense")]
    [InlineData("10.0.0.1")]
    public void A_bad_range_does_not_parse(string text) =>
        Assert.ThrowsAny<FormatException>(() => OutboundAddressRule.ParseRanges(text));

    [Theory]
    [InlineData("https://127.1/")]
    [InlineData("https://2130706433/")]
    [InlineData("https://0x7f.0.0.1/")]
    [InlineData("https://0177.0.0.1/")]
    [InlineData("https://0x7f000001/")]
    [InlineData("https://[::ffff:127.0.0.1]/")]
    [InlineData("https://[::ffff:7f00:1]/")]
    [InlineData("https://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[fd00:ec2::254]/")]
    [InlineData("https://10.0.0.1:8443/hook")]
    [InlineData("https://localhost/")]
    [InlineData("https://LOCALHOST./")]
    [InlineData("https://api.localhost/")]
    [InlineData("https://printer.local/")]
    [InlineData("https://db.internal/")]
    [InlineData("https://router.home.arpa/")]
    [InlineData("https://box.localdomain./")]
    public void A_local_or_private_host_is_not_allowed(string url)
    {
        var check = OutboundUrl.Check(url, allowHttp: false, Strict);
        Assert.True(check.Problem == OutboundUrlProblem.NotAllowed, $"{url}: {check.Problem} {check.Reason}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("hooks.example.com/x")]
    [InlineData("/relative")]
    [InlineData("ftp://hooks.example.com/")]
    [InlineData("http://hooks.example.com/")]
    [InlineData("https://user:pass@hooks.example.com/")]
    [InlineData("https://user@hooks.example.com/")]
    [InlineData("https://hooks.example.com/#frag")]
    [InlineData("https://hooks.example.com/a b")]
    [InlineData("https://hooks\t.example.com/")]
    [InlineData("https://hooks/")]
    [InlineData("https://hooks.123/")]
    [InlineData("https://hooks.0x1f/")]
    [InlineData("https://-bad.example.com/")]
    [InlineData("https://bad_.example.com/")]
    [InlineData("https://[fe80::1%25en0]/")]
    public void A_malformed_url_is_invalid(string url)
    {
        var check = OutboundUrl.Check(url, allowHttp: false, Strict);
        Assert.True(check.Problem == OutboundUrlProblem.Invalid, $"{url}: {check.Problem} {check.Reason}");
    }

    [Fact]
    public void A_url_too_long_is_invalid() =>
        Assert.Equal(OutboundUrlProblem.Invalid, OutboundUrl.Check("https://hooks.example.com/" + new string('a', 2048), false, Strict).Problem);

    // Spec 0101, AC-3: refused when the webhook is saved, not only when it is sent.
    [Fact]
    public void An_address_of_this_server_is_not_allowed()
    {
        HashSet<IPAddress> own = [IPAddress.Parse("203.0.113.9")];
        Assert.Equal(OutboundUrlProblem.NotAllowed, OutboundUrl.Check("https://203.0.113.9/hook", false, Strict, own).Problem);
        Assert.Equal(OutboundUrlProblem.NotAllowed, OutboundUrl.Check("https://[::ffff:203.0.113.9]/hook", false, Strict, own).Problem);
        Assert.Equal(OutboundUrlProblem.None, OutboundUrl.Check("https://8.8.8.8/hook", false, Strict, own).Problem);
    }

    [Theory]
    [InlineData("https://hooks.example.com/orvano")]
    [InlineData("https://hooks.example.com:8443/orvano?token=abc")]
    [InlineData("https://hooks.example.com./x")]
    [InlineData("https://bücher.example/hook")]
    [InlineData("https://hooks.example.com/a@b")]
    [InlineData("https://hooks.example.com/?q=%25")]
    [InlineData("https://8.8.8.8/hook")]
    [InlineData("https://[2606:4700:4700::1111]/hook")]
    public void A_public_https_url_passes(string url)
    {
        var check = OutboundUrl.Check(url, allowHttp: false, Strict);
        Assert.True(check.Problem == OutboundUrlProblem.None, $"{url}: {check.Problem} {check.Reason}");
    }

    [Fact]
    public void Http_and_loopback_need_their_settings()
    {
        var loopback = new OutboundAddressRule(OutboundAddressRule.ParseRanges("127.0.0.0/8,::1/128"));
        Assert.Equal(OutboundUrlProblem.None, OutboundUrl.Check("http://hooks.example.com/", true, Strict).Problem);
        Assert.Equal(OutboundUrlProblem.None, OutboundUrl.Check("http://127.0.0.1:3000/hook", true, loopback).Problem);
        Assert.Equal(OutboundUrlProblem.None, OutboundUrl.Check("http://localhost:3000/hook", true, loopback).Problem);
        Assert.Equal(OutboundUrlProblem.NotAllowed, OutboundUrl.Check("http://127.0.0.1:3000/hook", true, Strict).Problem);
    }

    [Fact]
    public void The_host_of_a_log_line_drops_the_path_and_query() =>
        Assert.Equal("hooks.example.com:8443", OutboundUrl.HostOf(new Uri("https://hooks.example.com:8443/secret/path?token=abc")));

    [Fact]
    public void The_redacted_url_keeps_no_query() =>
        Assert.Equal("https://hooks.example.com/a?redacted", WebhookUrl.Redacted("https://hooks.example.com/a?token=abc&b=c"));

    private sealed class FixedDns(params string[] addresses) : IOutboundDns
    {
        public int Calls { get; private set; }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Calls++;
            return addresses.Length == 1 && addresses[0] == "fail"
                ? throw new SocketException((int)SocketError.HostNotFound)
                : Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());
        }
    }

    [Fact]
    public async Task The_connector_refuses_a_name_when_any_address_is_denied_or_there_are_too_many()
    {
        async Task<OutboundRefusal?> Refusal(params string[] answers)
        {
            try
            {
                await new GuardedConnector(Strict, new FixedDns(answers), null).ResolveAsync("hooks.example.com", Cancel);
                return null;
            }
            catch (OutboundRefusedException e)
            {
                return e.Refusal;
            }
        }

        Assert.Null(await Refusal("8.8.8.8", "2606:4700:4700::1111"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await Refusal("8.8.8.8", "127.0.0.1"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await Refusal("::ffff:169.254.169.254"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await Refusal("fe80::1%5"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await Refusal());
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await Refusal([.. Enumerable.Range(1, 17).Select(i => $"8.8.8.{i}")]));
        Assert.Null(await Refusal([.. Enumerable.Range(1, 16).Select(i => $"8.8.8.{i}")]));
        Assert.Equal(OutboundRefusal.DnsFailed, await Refusal("fail"));
    }

    [Fact]
    public async Task The_connector_checks_a_literal_without_asking_dns()
    {
        var dns = new FixedDns("8.8.8.8");
        var connector = new GuardedConnector(Strict, dns, null);
        Assert.Equal([IPAddress.Parse("1.1.1.1")], await connector.ResolveAsync("1.1.1.1", Cancel));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, (await Assert.ThrowsAsync<OutboundRefusedException>(() => connector.ResolveAsync("[::1]", Cancel))).Refusal);
        Assert.Equal(0, dns.Calls);
    }

    [Theory]
    [InlineData("*", "db.row.created", "default.posts", true)]
    [InlineData("db.row.created", "db.row.created", "default.posts", true)]
    [InlineData("db.row.*", "db.row.deleted", "default.posts", true)]
    [InlineData("db.default.posts.*", "db.row.updated", "default.posts", true)]
    [InlineData("db.default.posts.created", "db.row.created", "default.posts", true)]
    [InlineData("db.default.posts.created", "db.row.updated", "default.posts", false)]
    [InlineData("db.default.posts.*", "db.row.created", "default.drafts", false)]
    [InlineData("db.default.posts.*", "db.row.created", "shop.posts", false)]
    [InlineData("db.shop.*.*", "db.row.deleted", "shop.orders", true)]
    [InlineData("db.*.posts.created", "db.row.created", "shop.posts", true)]
    [InlineData("db.*.*.*", "db.row.created", "shop.posts", true)]
    [InlineData("db.*.*.*", "storage.file.created", "avatars", false)]
    [InlineData("db.posts.*", "db.row.created", "default.posts", false)]
    [InlineData("db.*.*", "db.row.created", "shop.posts", true)]
    [InlineData("db.*.created", "db.row.created", "default.anything", true)]
    [InlineData("*.*.created", "storage.file.created", "avatars", true)]
    [InlineData("storage.avatars.*", "storage.file.deleted", "avatars", true)]
    [InlineData("user.created", "user.created", null, true)]
    [InlineData("user.*", "user.updated", null, true)]
    [InlineData("user.*", "user_session.created", null, false)]
    [InlineData("db.*", "db.row.created", "posts", false)]
    [InlineData("*.*", "user.created", null, true)]
    public void A_pattern_matches_by_type_or_topic_part_by_part(string pattern, string type, string? resource, bool matches) =>
        Assert.Equal(matches, EventPattern.Parse(pattern)!.Matches(type, resource));

    [Theory]
    [InlineData(new[] { "db.default.posts.*" }, null)]
    [InlineData(new[] { "db.shop.*.*", "db.*.posts.created" }, null)]
    [InlineData(new[] { "database.created", "database.deleted" }, null)]
    [InlineData(new[] { "db.posts.*" }, "matches no event")]
    [InlineData(new[] { "storage.a.b.created" }, "matches no event")]
    [InlineData(new[] { "*" }, null)]
    [InlineData(new[] { "user.created", "db.row.*" }, null)]
    [InlineData(new[] { "api_key.created" }, "matches no event")]
    [InlineData(new[] { "db.*" }, "matches no event")]
    [InlineData(new[] { "db.posts.renamed" }, "matches no event")]
    [InlineData(new[] { "DB.posts.*" }, "is not an event pattern")]
    [InlineData(new[] { "db..created" }, "is not an event pattern")]
    [InlineData(new[] { "a.b.c.d.e" }, "is not an event pattern")]
    [InlineData(new[] { "a.b.c.d" }, "matches no event")]
    [InlineData(new[] { "user" }, "is not an event pattern")]
    [InlineData(new[] { "user.created", "user.created" }, "listed twice")]
    [InlineData(new string[0], "Give 1 to 50")]
    public void A_pattern_list_is_checked(string[] patterns, string? problem)
    {
        var set = EventPatternSet.Parse(patterns, 50, "webhook", out var found);
        if (problem is null)
        {
            Assert.NotNull(set);
            Assert.Null(found);
        }
        else
        {
            Assert.Null(set);
            Assert.Contains(problem, found, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void More_than_fifty_patterns_or_a_null_one_are_refused()
    {
        Assert.Null(EventPatternSet.Parse([.. Enumerable.Range(0, 51).Select(i => $"db.default.t{i}.created")], 50, "webhook", out var tooMany));
        Assert.Contains("at most 50", tooMany, StringComparison.Ordinal);
        Assert.NotNull(EventPatternSet.Parse([.. Enumerable.Range(0, 50).Select(i => $"db.default.t{i}.created")], 50, "webhook", out _));
        Assert.Null(EventPatternSet.Parse(["user.created", null], 50, "webhook", out _));
    }

    [Fact]
    public void The_signature_matches_the_standard_webhooks_vector()
    {
        // The Standard Webhooks reference test vector.
        var key = WebhookSecret.KeyOf(new SecretValue("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"));
        var signature = WebhookSigner.Sign("msg_p5jXN8AQM9LWM0D4loKWxJek", 1614265330, Encoding.UTF8.GetBytes("{\"test\": 2432232314}"), [key]);
        Assert.Equal("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=", signature);
    }

    [Fact]
    public void Two_keys_sign_twice_space_separated_newest_first()
    {
        var newer = WebhookSecret.KeyOf(WebhookSecret.New());
        var older = WebhookSecret.KeyOf(WebhookSecret.New());
        var body = Encoding.UTF8.GetBytes("{}");
        var both = WebhookSigner.Sign("msg_1", 1, body, [newer, older]).Split(' ');
        Assert.Equal(2, both.Length);
        Assert.Equal(WebhookSigner.Sign("msg_1", 1, body, [newer]), both[0]);
        Assert.Equal(WebhookSigner.Sign("msg_1", 1, body, [older]), both[1]);
    }

    [Fact]
    public void A_new_secret_is_whsec_and_32_random_bytes()
    {
        var secret = WebhookSecret.New().Reveal();
        Assert.Matches("^whsec_[A-Za-z0-9+/]{43}=$", secret);
        Assert.Equal(32, WebhookSecret.KeyOf(new SecretValue(secret)).Length);
        Assert.NotEqual(secret, WebhookSecret.New().Reveal());
    }

    [Theory]
    [InlineData("connect_failed", true)]
    [InlineData("dns_failed", true)]
    [InlineData("timeout", true)]
    [InlineData("http_status", true)]
    [InlineData("tls_failed", true)]
    [InlineData("address_not_allowed", false)]
    [InlineData("redirect", false)]
    [InlineData("secret_unavailable", false)]
    [InlineData("backlog", false)]
    public void Only_transient_failures_are_retryable(string error, bool retryable) =>
        Assert.Equal(retryable, DeliveryOutcome.Fail(error).Retryable);
}
