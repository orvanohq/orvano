using System.Net;
using System.Text;
using Orvano.Executor.Egress;
using Orvano.Infrastructure.Outbound;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The egress proxy's request, host and address rules (spec 0053, AC-7 and Egress denied ranges).</summary>
public sealed class EgressRuleTests
{
    [Theory]
    [InlineData("Example.COM", "example.com")]
    [InlineData("example.com.", "example.com")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("93.184.216.34", "93.184.216.34")]
    [InlineData("[2606:4700::1111]", "[2606:4700::1111]")]
    public void A_host_is_normalized_before_any_check(string raw, string expected)
    {
        Assert.Equal(expected, EgressHost.Normalize(raw, out var numeric));
        Assert.False(numeric);
    }

    [Theory]
    [InlineData("2130706433")]
    [InlineData("0x7f.1")]
    [InlineData("0177.0.0.1")]
    [InlineData("127.1")]
    [InlineData("0x7f000001")]
    [InlineData("017700000001")]
    public void A_numeric_host_in_any_form_but_a_dotted_quad_is_refused_as_an_address(string raw)
    {
        Assert.Null(EgressHost.Normalize(raw, out var numeric));
        Assert.True(numeric);
    }

    [Theory]
    [InlineData("")]
    [InlineData("exa mple.com")]
    [InlineData("[fe80::1%eth0]")]
    [InlineData("[::1")]
    [InlineData("under_score.example.com")]
    public void A_malformed_host_is_refused(string raw) => Assert.Null(EgressHost.Normalize(raw, out _));

    [Theory]
    [InlineData("*", "anything.example", true)]
    [InlineData("api.example.com", "api.example.com", true)]
    [InlineData("api.example.com", "example.com", false)]
    [InlineData("*.example.com", "a.example.com", true)]
    [InlineData("*.example.com", "a.b.example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "badexample.com", false)]
    public void A_host_pattern_matches_exact_names_and_names_under_a_wildcard(string pattern, string host, bool matches) =>
        Assert.Equal(matches, HostPattern.Matches([pattern], host));

    [Theory]
    [InlineData("*", true)]
    [InlineData("*.example.com", true)]
    [InlineData("example.com", true)]
    [InlineData("ex*.com", false)]
    [InlineData("*example.com", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("", false)]
    public void Only_names_and_name_wildcards_are_valid_patterns(string pattern, bool valid) => Assert.Equal(valid, HostPattern.IsValid(pattern));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("3fff::1")]
    public void Private_loopback_link_local_and_reserved_addresses_are_denied(string address) =>
        Assert.True(Ranges().IsDenied(IPAddress.Parse(address)));

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700::1111")]
    [InlineData("::ffff:1.1.1.1")]
    public void Public_addresses_pass(string address) => Assert.False(Ranges().IsDenied(IPAddress.Parse(address)));

    [Fact]
    public void Allow_private_lifts_only_its_own_network()
    {
        var ranges = Ranges(allow: ["192.168.10.0/24"]);

        Assert.False(ranges.IsDenied(IPAddress.Parse("192.168.10.7")));
        Assert.True(ranges.IsDenied(IPAddress.Parse("192.168.11.7")));
    }

    [Fact]
    public void Allow_private_never_lifts_loopback_the_pool_or_the_executor_networks()
    {
        var ranges = Ranges(allow: ["127.0.0.0/8", "10.0.0.0/8", "172.18.0.0/16"], always: ["10.213.0.0/16", "172.18.0.0/16"]);

        Assert.True(ranges.IsDenied(IPAddress.Parse("127.0.0.1")));
        Assert.True(ranges.IsDenied(IPAddress.Parse("10.213.4.5")));
        Assert.True(ranges.IsDenied(IPAddress.Parse("172.18.0.3")));
        Assert.True(ranges.IsDenied(IPAddress.Parse("::ffff:10.213.4.5")));
        Assert.False(ranges.IsDenied(IPAddress.Parse("10.9.9.9")));
    }

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.170.2")]
    [InlineData("169.254.170.23")]
    [InlineData("169.254.1.1")]
    [InlineData("100.100.100.200")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%2")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd00:ec2::254%2")]
    [InlineData("fd00:ec2::23")]
    [InlineData("fd20:ce::254")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    public void Allow_private_never_lifts_metadata_credential_link_local_or_unspecified_addresses(string address)
    {
        var all = Ranges(allow: ["0.0.0.0/0", "::/0"]);
        var named = Ranges(allow: ["169.254.0.0/16", "100.64.0.0/10", "fe80::/10", "fd00::/8", "0.0.0.0/8", "::/96"]);

        Assert.True(all.IsDenied(IPAddress.Parse(address)));
        Assert.True(named.IsDenied(IPAddress.Parse(address)));
        Assert.False(named.IsDenied(IPAddress.Parse("100.64.0.1")));
        Assert.False(named.IsDenied(IPAddress.Parse("fd00::1")));
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("192.0.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("203.0.113.1")]
    [InlineData("240.0.0.1")]
    [InlineData("2606:4700::1111")]
    [InlineData("64:ff9b::101:101")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("100::1")]
    [InlineData("2001::1")]
    [InlineData("2001:2::1")]
    [InlineData("2001:10::1")]
    [InlineData("2001:20::1")]
    [InlineData("2001:100::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002::1")]
    [InlineData("3fff::1")]
    [InlineData("4000::1")]
    [InlineData("fec0::1")]
    public void The_proxy_refuses_what_an_outbound_request_of_orvano_refuses(string address) =>
        Assert.Equal(!OutboundAddressRule.Strict.IsAllowed(IPAddress.Parse(address)), Ranges().IsDenied(IPAddress.Parse(address)));

    [Fact]
    public void A_connect_names_its_host_and_port()
    {
        var parse = Parse("CONNECT api.example.com:443 HTTP/1.1\r\nHost: api.example.com:443");

        Assert.Equal(EgressRefusal.None, parse.Refusal);
        Assert.True(parse.Request!.IsConnect);
        Assert.Equal("api.example.com", parse.Request.Host);
        Assert.Equal(443, parse.Request.Port);
    }

    [Fact]
    public void A_plain_request_keeps_its_path_and_drops_proxy_and_hop_headers()
    {
        var parse = Parse("GET http://api.example.com/v1/items?a=1 HTTP/1.1\r\nHost: api.example.com\r\nProxy-Authorization: x\r\nConnection: keep-alive, X-Drop\r\nX-Drop: 1\r\nX-Keep: 2");

        Assert.Equal(EgressRefusal.None, parse.Refusal);
        var request = parse.Request!;
        Assert.False(request.IsConnect);
        Assert.Equal(80, request.Port);
        Assert.Equal("/v1/items?a=1", request.PathAndQuery);
        Assert.Equal(["X-Keep"], request.Headers.Select(h => h.Key));
        var upstream = Encoding.ASCII.GetString(request.UpstreamHead());
        Assert.StartsWith("GET /v1/items?a=1 HTTP/1.1\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("Connection: close\r\n", upstream, StringComparison.Ordinal);
        Assert.DoesNotContain("Proxy-Authorization", upstream, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET http://user:pass@api.example.com/ HTTP/1.1\r\nHost: api.example.com", "UserInfo")]
    [InlineData("CONNECT user@api.example.com:443 HTTP/1.1", "UserInfo")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nHost: other.example.com", "HostMismatch")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nHost: api.example.com\r\nHost: api.example.com", "BadRequest")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nTransfer-Encoding: chunked", "BadRequest")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nUpgrade: websocket", "BadRequest")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2", "BadRequest")]
    [InlineData("GET /relative HTTP/1.1\r\nHost: api.example.com", "BadRequest")]
    [InlineData("GET https://api.example.com/ HTTP/1.1", "BadRequest")]
    [InlineData("CONNECT api.example.com HTTP/1.1", "BadRequest")]
    [InlineData("CONNECT api.example.com:0443 HTTP/1.1", "BadRequest")]
    [InlineData("CONNECT api.example.com:70000 HTTP/1.1", "BadRequest")]
    [InlineData("CONNECT 2130706433:80 HTTP/1.1", "AddressNotAllowed")]
    [InlineData("CONNECT 0x7f.1:80 HTTP/1.1", "AddressNotAllowed")]
    [InlineData("GET http://api.example.com/#frag HTTP/1.1", "BadRequest")]
    [InlineData("GET http://api.example.com/ HTTP/2.0", "BadRequest")]
    [InlineData("GET  http://api.example.com/ HTTP/1.1", "BadRequest")]
    [InlineData("GET http://api.example.com/ HTTP/1.1\r\nBad Header: 1", "BadRequest")]
    public void A_request_that_breaks_a_rule_is_refused(string head, string refusal) =>
        Assert.Equal(Enum.Parse<EgressRefusal>(refusal), Parse(head).Refusal);

    [Fact]
    public void A_head_with_a_control_or_non_ascii_byte_is_refused()
    {
        Assert.Equal(EgressRefusal.BadRequest, Parse("GET http://api.example.com/\u0001 HTTP/1.1").Refusal);
        Assert.Equal(EgressRefusal.BadRequest, EgressRequest.Parse([.. "GET http://"u8, 0xC3, 0xA9, .. " HTTP/1.1"u8]).Refusal);
    }

    [Fact]
    public void A_head_over_the_size_or_header_cap_is_refused()
    {
        Assert.Equal(EgressRefusal.BadRequest, Parse("GET http://a.example/ HTTP/1.1\r\nX: " + new string('a', 17 * 1024)).Refusal);
        var many = string.Concat(Enumerable.Range(0, 101).Select(i => $"\r\nX-{i}: 1"));
        Assert.Equal(EgressRefusal.BadRequest, Parse("GET http://a.example/ HTTP/1.1" + many).Refusal);
    }

    private static EgressParse Parse(string head) => EgressRequest.Parse(Encoding.ASCII.GetBytes(head));

    private static DeniedRanges Ranges(string[]? allow = null, string[]? always = null) =>
        new([.. (allow ?? []).Select(IPNetwork.Parse)], () => [.. (always ?? []).Select(IPNetwork.Parse)]);
}
