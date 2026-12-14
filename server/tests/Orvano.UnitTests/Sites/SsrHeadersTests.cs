using Microsoft.AspNetCore.Http;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests.Sites;

/// <summary>Spec 0082, AC-8 and the security model: what an SSR forward sends to the instance and what comes back.</summary>
public sealed class SsrHeadersTests
{
    private static List<SandboxHeader> Forward(HeaderDictionary headers, string? client = "203.0.113.7") =>
        SsrHeaders.ForRequest(headers, client, "https", "shop.sites.example.com") ?? throw new InvalidOperationException("refused");

    [Fact]
    public void Hop_by_hop_framing_and_client_forwarding_headers_are_dropped_and_ours_are_set()
    {
        var headers = new HeaderDictionary
        {
            ["Host"] = "shop.sites.example.com",
            ["Accept"] = "text/html",
            ["Connection"] = "keep-alive, X-Secret-Hop",
            ["X-Secret-Hop"] = "1",
            ["Keep-Alive"] = "timeout=5",
            ["Upgrade"] = "h2c",
            ["TE"] = "trailers",
            ["Proxy-Authorization"] = "Basic x",
            ["Content-Length"] = "10",
            ["Transfer-Encoding"] = "chunked",
            ["Expect"] = "100-continue",
            ["Forwarded"] = "for=1.2.3.4",
            ["X-Forwarded-For"] = "1.2.3.4",
            ["X-Forwarded-Host"] = "evil.example.com",
            ["x-forwarded-proto"] = "http",
            ["X-Real-IP"] = "1.2.3.4",
            ["Orvano-Custom-Domain"] = "1",
        };

        var sent = Forward(headers);

        Assert.Equal(
            ["Accept", "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host"],
            sent.Select(h => h.Name));
        Assert.Equal("203.0.113.7", sent.Single(h => h.Name == "X-Forwarded-For").Value);
        Assert.Equal("https", sent.Single(h => h.Name == "X-Forwarded-Proto").Value);
        Assert.Equal("shop.sites.example.com", sent.Single(h => h.Name == "X-Forwarded-Host").Value);
    }

    [Fact]
    public void No_client_address_sends_no_forwarded_for()
    {
        var sent = Forward(new HeaderDictionary { ["Accept"] = "*/*" }, client: null);
        Assert.DoesNotContain(sent, h => h.Name == "X-Forwarded-For");
    }

    [Fact]
    public void Cookies_and_authorization_pass_to_the_app()
    {
        var sent = Forward(new HeaderDictionary { ["Cookie"] = "cart=3", ["Authorization"] = "Bearer app-token" });
        Assert.Contains(sent, h => h.Name == "Cookie" && h.Value == "cart=3");
        Assert.Contains(sent, h => h.Name == "Authorization");
    }

    [Fact]
    public void Too_many_or_too_large_headers_are_refused()
    {
        var many = new HeaderDictionary();
        for (var i = 0; i < SsrHeaders.MaxRequestHeaders; i++)
        {
            many[$"X-{i}"] = "1";
        }

        Assert.Null(SsrHeaders.ForRequest(many, "203.0.113.7", "https", "shop.sites.example.com"));

        var large = new HeaderDictionary { ["X-Big"] = new string('a', SsrHeaders.MaxRequestHeaderBytes) };
        Assert.Null(SsrHeaders.ForRequest(large, null, "https", "shop.sites.example.com"));
    }

    [Theory]
    [InlineData("Connection", false)]
    [InlineData("Keep-Alive", false)]
    [InlineData("Transfer-Encoding", false)]
    [InlineData("Upgrade", false)]
    [InlineData("Alt-Svc", false)]
    [InlineData("alt-svc", false)]
    [InlineData(":status", false)]
    [InlineData("X-Named-By-Connection", false)]
    [InlineData("Content-Type", true)]
    [InlineData("Cache-Control", true)]
    [InlineData("Set-Cookie", true)]
    [InlineData("Location", true)]
    public void An_answer_header_passes_unless_it_is_hop_by_hop_or_alt_svc(string name, bool passes)
    {
        var named = SsrHeaders.ConnectionNamed([new SandboxHeader("Connection", "close, X-Named-By-Connection")]);
        Assert.Equal(passes, SsrHeaders.Passes(name, named));
    }

    [Theory]
    [InlineData("cart=3; Path=/; HttpOnly", "shop.sites.example.com", true)]
    [InlineData("cart=3; Domain=shop.sites.example.com", "shop.sites.example.com", true)]
    [InlineData("cart=3; Domain=.shop.sites.example.com", "shop.sites.example.com", true)]
    [InlineData("cart=3; domain=SHOP.sites.example.com", "shop.sites.example.com:8443", true)]
    [InlineData("cart=3; Domain=sites.example.com", "shop.sites.example.com", false)]
    [InlineData("cart=3; Domain=example.com", "shop.sites.example.com", false)]
    [InlineData("cart=3; Domain=other.sites.example.com", "shop.sites.example.com", false)]
    [InlineData("__Host-orvano_session=x; Path=/; Secure", "shop.sites.example.com", false)]
    [InlineData("__host-orvano_session=x; Path=/; Secure", "shop.sites.example.com", false)]
    [InlineData("__Secure-orvano_x=1; Secure", "shop.sites.example.com", false)]
    [InlineData("__Host-cart=1; Path=/; Secure", "shop.sites.example.com", true)]
    public void A_cookie_passes_only_for_the_request_host_and_never_an_orvano_name(string setCookie, string host, bool allowed) =>
        Assert.Equal(allowed, SsrHeaders.CookieAllowed(setCookie, host));

    [Theory]
    [InlineData("/", "/", null)]
    [InlineData("/products/7?q=1&b=%20", "/products/7", "q=1&b=%20")]
    [InlineData("/a%2Fb", "/a%2Fb", null)]
    [InlineData("/?", "/", "")]
    public void The_target_splits_as_received(string raw, string path, string? query)
    {
        var target = SsrHeaders.Target(raw);
        Assert.NotNull(target);
        Assert.Equal(path, target.Value.Path);
        Assert.Equal(query, target.Value.Query);
    }

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("http://evil.example.com/")]
    public void A_target_not_in_origin_form_is_refused(string raw) => Assert.Null(SsrHeaders.Target(raw));
}
