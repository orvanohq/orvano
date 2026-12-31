using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.UnitTests;

/// <summary>The console's own address: its rules at startup, the links and the host of a request (spec 0105, AC-1, AC-3, AC-6, AC-11).</summary>
public sealed class ConsoleHostTests
{
    private const string Api = "https://api.example.com";

    private static PublicUrlOptions Settings(string? console, string api = Api) => new() { PublicUrl = api, ConsoleUrl = console };

    [Theory]
    [InlineData(null, Api)]
    [InlineData("", Api)]
    [InlineData("  ", Api)]
    [InlineData("https://console.example.com", "https://console.example.com")]
    [InlineData("HTTPS://Console.Example.com:443/", "https://console.example.com")]
    [InlineData("https://console.example.com:8443", "https://console.example.com:8443")]
    public void Console_links_use_the_console_address_and_everything_else_the_api_address(string? value, string console)
    {
        var options = Settings(value);
        Assert.True(new PublicUrlOptionsValidator().Validate(null, options).Succeeded);
        var url = new PublicUrl(Options.Create(options));
        Assert.Equal(Api, url.Origin);
        Assert.Equal(console, url.ConsoleOrigin);
        Assert.Equal(console + "/console/invite/#t", url.Console("/console/invite/#t"));
    }

    [Theory]
    [InlineData("console.example.com", Api, "absolute http or https URL")]
    [InlineData("https://console.example.com/console", Api, "no path, query or fragment")]
    [InlineData("http://console.example.com", Api, "must use https")]
    [InlineData("https://api.example.com", Api, "another host name")]
    [InlineData("https://API.example.com.:8443", Api, "another host name")]
    [InlineData("https://console.localhost", "http://api.localhost", "same scheme")]
    [InlineData("http://console.localhost", "https://api.localhost", "same scheme")]
    public void A_bad_console_address_stops_startup_and_names_both_settings(string console, string api, string rule)
    {
        var result = new PublicUrlOptionsValidator().Validate(null, Settings(console, api));
        Assert.True(result.Failed);
        Assert.Contains(rule, result.FailureMessage, StringComparison.Ordinal);
        foreach (var name in (string[])["Api:ConsoleUrl", "ORVANO_CONSOLE_URL", "ORVANO_CONSOLE_DOMAIN", "Api:PublicUrl", "ORVANO_PUBLIC_URL", "ORVANO_DOMAIN"])
        {
            Assert.Contains(name, result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("https", "console.example.com", HostKind.Console)]
    [InlineData("https", "CONSOLE.example.com.:443", HostKind.Console)]
    [InlineData("http", "console.example.com:8080", HostKind.Console)]
    [InlineData("https", "api.example.com", HostKind.Api)]
    [InlineData("https", "unknown.example.com", HostKind.Api)]
    [InlineData("https", "console.example.com.evil.example", HostKind.Api)]
    [InlineData("https", "a.console.example.com", HostKind.Api)]
    [InlineData("https", "", HostKind.Api)]
    [InlineData("https", "localhost", HostKind.Api)]
    [InlineData("http", "api.localhost", HostKind.Api)]
    [InlineData("http", "10.0.0.5", HostKind.Api)]
    [InlineData("http", "localhost.evil.example", HostKind.Api)]
    [InlineData("http", "localhost:8080", HostKind.Local)]
    [InlineData("http", "127.0.0.1:8080", HostKind.Local)]
    [InlineData("http", "[::1]:8080", HostKind.Local)]
    public void The_host_name_and_scheme_decide_the_kind(string scheme, string host, HostKind kind)
    {
        Assert.Equal(kind, Of(Settings("https://console.example.com"), scheme, host));
        Assert.Equal(HostKind.Shared, Of(Settings(null), scheme, host));
    }

    [Fact]
    public void A_local_api_address_is_the_api_host_and_a_claim_over_plain_http_still_works_behind_https()
    {
        Assert.Equal(HostKind.Api, Of(Settings("http://console.localhost:8080", "http://localhost:8080"), "http", "localhost:8080"));
        Assert.Equal(HostKind.Local, Of(Settings("https://console.localhost", "https://localhost"), "http", "localhost:8080"));
        Assert.Equal(HostKind.Api, Of(Settings("https://console.localhost", "https://localhost"), "https", "localhost"));
    }

    [Theory]
    [InlineData("http", HostKind.Local)]
    [InlineData("https", HostKind.Console)]
    public void A_console_on_localhost_leaves_plain_http_from_inside_the_server_alone(string scheme, HostKind kind) =>
        Assert.Equal(kind, Of(Settings("https://localhost"), scheme, "localhost"));

    [Theory]
    [InlineData("xn--bcher-kva.example.com", HostKind.Console)]
    [InlineData("XN--BCHER-KVA.example.com:443", HostKind.Console)]
    [InlineData("xn--bcher-kvb.example.com", HostKind.Api)]
    public void An_international_name_is_compared_as_the_browser_sends_it(string host, HostKind kind)
    {
        foreach (var setting in (string[])["https://xn--bcher-kva.example.com", "https://bücher.example.com"])
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Headers.Host = host;
            Assert.Equal(kind, new ConsoleHost(Options.Create(Settings(setting))).Of(context));
        }
    }

    [Fact]
    public void A_forwarded_host_is_never_read()
    {
        var context = Request("https", "api.example.com");
        context.Request.Headers["X-Forwarded-Host"] = "console.example.com";
        Assert.Equal(HostKind.Api, new ConsoleHost(Options.Create(Settings("https://console.example.com"))).Of(context));
    }

    private static HostKind Of(PublicUrlOptions options, string scheme, string host) => new ConsoleHost(Options.Create(options)).Of(Request(scheme, host));

    private static DefaultHttpContext Request(string scheme, string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        return context;
    }
}
