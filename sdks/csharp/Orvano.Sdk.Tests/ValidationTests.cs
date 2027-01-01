using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>Spec 0073, AC-5: the options are checked before any request, and no message holds a secret.</summary>
public sealed class ValidationTests
{
    private static OrvanoServerOptions Valid() => new() { Url = new Uri(Fakes.Url), Project = Fakes.Project, ApiKey = Fakes.ApiKey };

    [Theory]
    [InlineData("http://orvano.example.com")]
    [InlineData("https://user:pw@orvano.example.com")]
    [InlineData("https://orvano.example.com/api")]
    [InlineData("https://orvano.example.com/?a=1")]
    [InlineData("https://orvano.example.com/#x")]
    [InlineData("ftp://orvano.example.com")]
    public void A_bad_url_is_refused(string url)
    {
        var error = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Url = new Uri(url) }));
        Assert.Equal("Url", error.ParamName);
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080/")]
    [InlineData("http://[::1]:8080")]
    [InlineData("http://app.localhost")]
    [InlineData("https://orvano.example.com/")]
    public void A_good_url_is_taken(string url)
    {
        using var server = new OrvanoServer(Valid() with { Url = new Uri(url) });
        Assert.False(server.Url.EndsWith('/'));
    }

    [Fact]
    public void Plain_http_to_another_host_needs_AllowInsecureHttp()
    {
        using var server = new OrvanoServer(Valid() with { Url = new Uri("http://orvano.internal"), AllowInsecureHttp = true });
        Assert.Equal("http://orvano.internal", server.Url);
    }

    [Theory]
    [InlineData("prj_short")]
    [InlineData("PRJ_01hqz3v9k8m4n6p2r5s7t9w1x3")]
    [InlineData("prj_01hqz3v9k8m4n6p2r5s7t9w1xu")]
    public void A_bad_project_is_refused(string project)
    {
        var error = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Project = project }));
        Assert.Equal("Project", error.ParamName);
    }

    // "$" in a pattern also matches before a last line feed.
    [Fact]
    public void A_last_line_feed_is_refused_in_the_project_and_each_credential()
    {
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Project = Fakes.Project + "\n" }));
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { ApiKey = Fakes.ApiKey + "\n" }));
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { ApiKey = null, AgentToken = Fakes.AgentToken + "\n" }));
    }

    [Fact]
    public void Exactly_one_credential_is_needed_and_the_secret_never_shows()
    {
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { ApiKey = null }));
        var both = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { AgentToken = Fakes.AgentToken }));
        Assert.DoesNotContain(Fakes.ApiKey, both.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Fakes.AgentToken, both.ToString(), StringComparison.Ordinal);

        const string Wrong = "ork_this_is_a_secret_that_is_malformed_and_must_not_leak";
        var bad = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { ApiKey = Wrong }));
        Assert.DoesNotContain(Wrong, bad.ToString(), StringComparison.Ordinal);

        var token = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { ApiKey = null, AgentToken = Fakes.ApiKey }));
        Assert.DoesNotContain(Fakes.ApiKey, token.ToString(), StringComparison.Ordinal);

        using var agent = new OrvanoServer(Valid() with { ApiKey = null, AgentToken = Fakes.AgentToken });
    }

    [Fact]
    public void Options_never_print_the_secret()
    {
        var text = Valid().ToString();
        Assert.DoesNotContain(Fakes.ApiKey, text, StringComparison.Ordinal);
        Assert.Contains(Fakes.Project, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Timeout_and_attempts_are_bounded()
    {
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Timeout = Timeout.InfiniteTimeSpan }));
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { MaxAttempts = 0 }));
        Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { MaxAttempts = 11 }));
        using var ten = new OrvanoServer(Valid() with { MaxAttempts = 10 });
    }

    [Fact]
    public void A_timeout_longer_than_a_timer_can_run_is_refused()
    {
        var longest = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        using var server = new OrvanoServer(Valid() with { Timeout = longest });
        foreach (var timeout in new[] { longest + TimeSpan.FromMilliseconds(1), TimeSpan.MaxValue })
        {
            var error = Assert.Throws<ArgumentException>(() => new OrvanoServer(Valid() with { Timeout = timeout }));
            Assert.Equal("Timeout", error.ParamName);
            Assert.Contains("49.17:02:47.2940000", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Null_options_throw()
    {
        Assert.Throws<ArgumentNullException>(() => new OrvanoServer(null!));
    }
}
