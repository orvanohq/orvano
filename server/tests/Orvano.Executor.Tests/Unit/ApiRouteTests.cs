using System.Text;
using Orvano.Executor.Egress;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The egress API route's path rules and header rewrite (spec 0062, AC-16).</summary>
public sealed class ApiRouteTests
{
    [Theory]
    [InlineData("/v1/rows/notes")]
    [InlineData("/v1/rows/notes?filter=a.b&x=..")]
    [InlineData("/v1/functions/fn_1/call/a.b/c..d")]
    [InlineData("/v1/a%20b")]
    public void A_path_under_v1_passes(string path) => Assert.True(ApiRoute.IsAllowedPath(path));

    [Theory]
    [InlineData("/")]
    [InlineData("/v1")]
    [InlineData("/v2/rows")]
    [InlineData("/V1/rows")]
    [InlineData("/healthz")]
    [InlineData("/v1/../management/projects")]
    [InlineData("/v1/./rows")]
    [InlineData("/v1/rows/..")]
    [InlineData("/v1/rows/.")]
    [InlineData("/v1//rows")]
    [InlineData("/v1/rows\\..\\x")]
    [InlineData("/v1/%2e%2e/x")]
    [InlineData("/v1/%2E%2E/x")]
    [InlineData("/v1/a%2fb")]
    [InlineData("/v1/a%2Fb")]
    [InlineData("/v1/a%5cb")]
    [InlineData("/v1/a%5Cb")]
    public void A_path_outside_v1_or_one_that_could_climb_is_refused(string path) => Assert.False(ApiRoute.IsAllowedPath(path));

    [Fact]
    public void The_upstream_head_is_origin_form_with_the_forwarding_headers_removed_and_the_upstream_host()
    {
        var head = "POST http://orvano.internal/v1/rows/notes?a=1 HTTP/1.1\r\nHost: orvano.internal\r\nContent-Length: 2\r\n"
            + "Authorization: Bearer k\r\nForwarded: for=1.2.3.4\r\nX-Forwarded-For: 1.2.3.4\r\nx-forwarded-proto: https\r\n"
            + "Orvano-Sandbox-Source: v1.forged\r\nX-Real-Ip: 1.2.3.4\r\nOrvano-Client-Ip: 1.2.3.4\r\nProxy-Authorization: x\r\nContent-Type: application/json";
        var parse = EgressRequest.Parse(Encoding.ASCII.GetBytes(head));
        Assert.Equal(EgressRefusal.None, parse.Refusal);

        var upstream = Encoding.ASCII.GetString(ApiRoute.UpstreamHead(parse.Request!, new Uri("http://orvano:8080"), "v1.signed"));

        Assert.StartsWith("POST /v1/rows/notes?a=1 HTTP/1.1\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("\r\nHost: orvano:8080\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("\r\nAuthorization: Bearer k\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("\r\nContent-Type: application/json\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("\r\nContent-Length: 2\r\n", upstream, StringComparison.Ordinal);
        Assert.Contains("\r\nOrvano-Sandbox-Source: v1.signed\r\n", upstream, StringComparison.Ordinal);
        Assert.EndsWith("\r\nConnection: close\r\n\r\n", upstream, StringComparison.Ordinal);
        Assert.Equal(1, upstream.Split("Host:").Length - 1);
        foreach (var gone in new[] { "Forwarded", "X-Forwarded", "x-forwarded", "X-Real-Ip", "Orvano-Client-Ip", "v1.forged", "Proxy-Authorization", "orvano.internal" })
        {
            Assert.DoesNotContain(gone, upstream, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("GET /v1/rows?a=1 HTTP/1.1\r\nHost: orvano.internal", "GET http://orvano.internal/v1/rows?a=1 HTTP/1.1\r\nHost: orvano.internal")]
    [InlineData("GET /v1/rows HTTP/1.1\r\nhost:  orvano.internal:80", "GET http://orvano.internal:80/v1/rows HTTP/1.1\r\nhost:  orvano.internal:80")]
    [InlineData("GET http://orvano.internal/v1/rows HTTP/1.1\r\nHost: orvano.internal", "GET http://orvano.internal/v1/rows HTTP/1.1\r\nHost: orvano.internal")]
    [InlineData("GET http://example.com/v1/rows HTTP/1.1", "GET http://example.com/v1/rows HTTP/1.1")]
    [InlineData("GET /v1/rows HTTP/1.1", null)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nX-Host: orvano.internal", null)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal/x", null)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: user@orvano.internal", null)]
    [InlineData("GARBAGE", null)]
    public void A_tunnelled_head_is_put_in_absolute_form_by_its_host(string head, string? expected)
    {
        var form = ApiRoute.AbsoluteForm(Encoding.ASCII.GetBytes(head));

        Assert.Equal(expected, form is null ? null : Encoding.ASCII.GetString(form));
    }

    [Theory]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal", "orvano.internal", 80)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal:80", "orvano.internal", 80)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: ORVANO.internal.", "orvano.internal", 80)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: example.com", "example.com", 80)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal:8080", "orvano.internal", 8080)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal\r\nTransfer-Encoding: chunked", null, 0)]
    [InlineData("GET /v1/rows HTTP/1.1\r\nHost: orvano.internal\r\nHost: orvano.internal", null, 0)]
    public void An_origin_form_request_in_a_tunnel_is_checked_for_the_host_and_port_it_names(string head, string? host, int port)
    {
        var parse = EgressRequest.Parse(ApiRoute.AbsoluteForm(Encoding.ASCII.GetBytes(head))!);

        Assert.Equal(host, parse.Request?.Host);
        Assert.Equal(port, parse.Request?.Port ?? 0);
    }

    [Fact]
    public async Task A_prefixed_stream_hands_out_its_prefix_and_a_byte_taken_back_before_the_rest()
    {
        var stream = new PrefixedStream("bc"u8.ToArray(), new MemoryStream("de"u8.ToArray()));
        var first = await stream.ReadByteAsync(TestContext.Current.CancellationToken);
        stream.Unread((byte)first);
        stream.Unread((byte)'a');

        var all = new MemoryStream();
        await stream.CopyToAsync(all, TestContext.Current.CancellationToken);

        Assert.Equal("abcde", Encoding.ASCII.GetString(all.ToArray()));
    }

    [Theory]
    [InlineData("Forwarded", true)]
    [InlineData("x-forwarded-host", true)]
    [InlineData("X-Real-IP", true)]
    [InlineData("orvano-client-ip", true)]
    [InlineData("Proxy-Connection", true)]
    [InlineData("Authorization", false)]
    [InlineData("Orvano-Project", false)]
    public void The_route_drops_exactly_the_forwarding_headers(string name, bool dropped) => Assert.Equal(dropped, ApiRoute.IsDropped(name));
}
