using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.UnitTests;

/// <summary>The <c>Api:PublicUrl</c> rules and normalization (spec 0024, AC-1).</summary>
public sealed class PublicUrlTests
{
    [Theory]
    [InlineData("https://orvano.example.com", "https://orvano.example.com")]
    [InlineData("https://orvano.example.com/", "https://orvano.example.com")]
    [InlineData("HTTPS://Orvano.Example.COM:443", "https://orvano.example.com")]
    [InlineData("https://orvano.example.com:8443", "https://orvano.example.com:8443")]
    [InlineData("  https://orvano.example.com  ", "https://orvano.example.com")]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    [InlineData("http://localhost:3000", "http://localhost:3000")]
    [InlineData("http://console.localhost", "http://console.localhost")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080", "http://[::1]:8080")]
    [InlineData("http://LOCALHOST:80", "http://localhost")]
    public void A_good_value_is_normalized_to_its_origin(string value, string origin)
    {
        Assert.True(PublicUrl.TryNormalize(value, out var normalized, out var reason), reason);
        Assert.Equal(origin, normalized);
        Assert.Equal(origin + "/console/invite/#t", new PublicUrl(Options.Create(new PublicUrlOptions { PublicUrl = value })).Console("/console/invite/#t"));
    }

    [Theory]
    [InlineData(null, "is required")]
    [InlineData("", "is required")]
    [InlineData("   ", "is required")]
    [InlineData("orvano.example.com", "absolute http or https URL")]
    [InlineData("/console", "absolute http or https URL")]
    [InlineData("ftp://orvano.example.com", "absolute http or https URL")]
    [InlineData("https://user:secret@orvano.example.com", "user name or password")]
    [InlineData("https://orvano.example.com/console", "no path, query or fragment")]
    [InlineData("https://orvano.example.com/?a=b", "no path, query or fragment")]
    [InlineData("https://orvano.example.com/#top", "no path, query or fragment")]
    [InlineData("http://orvano.example.com", "must use https")]
    [InlineData("http://10.0.0.5", "must use https")]
    [InlineData("http://localhost.example.com", "must use https")]
    public void A_bad_value_is_refused_with_the_rule_it_broke(string? value, string rule)
    {
        Assert.False(PublicUrl.TryNormalize(value, out _, out var reason));
        Assert.Contains(rule, reason, StringComparison.Ordinal);

        var result = new PublicUrlOptionsValidator().Validate(null, new PublicUrlOptions { PublicUrl = value });
        Assert.True(result.Failed);
        Assert.Contains("Api:PublicUrl", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("ORVANO_PUBLIC_URL", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolving_the_service_never_reads_the_setting_and_a_link_needs_a_rooted_path()
    {
        var unset = new PublicUrl(Options.Create(new PublicUrlOptions()));
        Assert.Throws<InvalidOperationException>(() => unset.Origin);

        var url = new PublicUrl(Options.Create(new PublicUrlOptions { PublicUrl = "https://orvano.example.com" }));
        Assert.Throws<ArgumentException>(() => url.Console("console/invite/"));
    }
}
