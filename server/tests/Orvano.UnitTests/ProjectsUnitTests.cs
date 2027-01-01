using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Projects.Platforms;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The identifier rule of each platform type (spec 0012, "Platform identifiers", AC-10).</summary>
public sealed class PlatformIdentifierTests
{
    [Theory]
    [InlineData("https://app.example.com", "https://app.example.com")]
    [InlineData("HTTPS://App.Example.COM/", "https://app.example.com")]
    [InlineData("https://app.example.com:443", "https://app.example.com")]
    [InlineData("http://app.example.com:80", "http://app.example.com")]
    [InlineData("https://app.example.com:8443", "https://app.example.com:8443")]
    [InlineData("http://localhost", "http://localhost")]
    [InlineData("http://localhost:80", "http://localhost:80")]
    [InlineData("http://localhost:5173", "http://localhost:5173")]
    [InlineData("http://app.localhost:3000", "http://app.localhost:3000")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("http://[::1]:3000", "http://[::1]:3000")]
    [InlineData("http://192.168.1.10:3000", "http://192.168.1.10:3000")]
    [InlineData("http://0.0.0.0", "http://0.0.0.0")]
    [InlineData("https://0x7f.1.example.com", "https://0x7f.1.example.com")]
    [InlineData("https://app.0xyz", "https://app.0xyz")]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    [InlineData("  https://app.example.com  ", "https://app.example.com")]
    public void A_good_web_origin_is_stored_in_its_normal_form(string raw, string expected)
    {
        Assert.True(PlatformIdentifier.TryCreate(PlatformType.Web, raw, out var identifier, out var reason), reason);
        Assert.Equal(expected, identifier);
    }

    [Theory]
    [InlineData("")]
    [InlineData("app.example.com")]
    [InlineData("ftp://app.example.com")]
    [InlineData("https://user:pass@app.example.com")]
    [InlineData("https://app.example.com/path")]
    [InlineData("https://app.example.com?x=1")]
    [InlineData("https://app.example.com#top")]
    [InlineData("https://*.example.com")]
    [InlineData("https://app.example.com:0")]
    [InlineData("https://app.example.com:65536")]
    [InlineData("https://app.example.com:")]
    [InlineData("https://-bad.example.com")]
    [InlineData("https://[nope]")]
    [InlineData("null")]
    [InlineData("http://127.1")]
    [InlineData("http://2130706433")]
    [InlineData("http://0x7f.0.0.1")]
    [InlineData("http://127.0.0.0x1")]
    [InlineData("http://192.168.001.010")]
    [InlineData("http://999.1.1.1")]
    [InlineData("http://1.2.3.4.5")]
    [InlineData("http://app.example.0x")]
    public void A_bad_web_origin_is_refused_with_the_rule(string raw)
    {
        Assert.False(PlatformIdentifier.TryCreate(PlatformType.Web, raw, out _, out var reason));
        Assert.Contains("http:// or https://", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_host_over_253_characters_is_refused()
    {
        var host = string.Join('.', Enumerable.Repeat(new string('a', 60), 5));
        Assert.False(PlatformIdentifier.TryCreate(PlatformType.Web, "https://" + host, out _, out _));
    }

    [Theory]
    [InlineData("ios", "com.example.app", true)]
    [InlineData("ios", "com.example-co.App2", true)]
    [InlineData("ios", " com.example.app ", true)]
    [InlineData("ios", "app", false)]
    [InlineData("ios", "com..app", false)]
    [InlineData("ios", "com.example_app.x", false)]
    [InlineData("android", "com.example.app", true)]
    [InlineData("android", "com.example_co.app2", true)]
    [InlineData("android", "com.1example.app", false)]
    [InlineData("android", "com.example-co.app", false)]
    [InlineData("android", "app", false)]
    public void Bundle_ids_and_package_names_follow_their_rule(string type, string raw, bool valid)
    {
        Assert.Equal(valid, PlatformIdentifier.TryCreate(PlatformTypes.FromName(type), raw, out var identifier, out _));
        if (valid)
        {
            Assert.Equal(raw.Trim(), identifier);
        }
    }

    [Fact]
    public void Bundle_ids_and_package_names_have_a_length_limit()
    {
        Assert.False(PlatformIdentifier.TryCreate(PlatformType.Ios, "a." + new string('b', 154), out _, out _));
        Assert.False(PlatformIdentifier.TryCreate(PlatformType.Android, "a." + new string('b', 254), out _, out _));
    }
}

/// <summary>Matching a request's <c>Origin</c> to a web platform (spec 0012, AC-11).</summary>
public sealed class WebOriginTests
{
    [Theory]
    [InlineData("http://localhost", "http://localhost:5173", true)]
    [InlineData("http://localhost", "http://localhost", true)]
    [InlineData("http://localhost:3000", "http://localhost:3000", true)]
    [InlineData("http://localhost:3000", "http://localhost:5173", false)]
    [InlineData("http://localhost:80", "http://localhost", true)]
    [InlineData("https://app.example.com", "https://app.example.com", true)]
    [InlineData("https://app.example.com", "https://app.example.com:443", true)]
    [InlineData("https://app.example.com", "https://app.example.com:8443", false)]
    [InlineData("https://app.example.com", "http://app.example.com", false)]
    [InlineData("https://app.example.com", "https://APP.example.com", true)]
    [InlineData("https://app.example.com", "https://other.example.com", false)]
    [InlineData("https://app.example.com", "null", false)]
    [InlineData("https://app.example.com", "", false)]
    public void An_origin_matches_by_scheme_host_and_the_port_rule(string platform, string origin, bool matches)
    {
        Assert.True(WebOrigin.TryParse(platform, out var registered, out _));
        Assert.Equal(matches, WebOrigin.TryParse(origin, out var sent, out _) && registered.Matches(sent));
    }

    [Theory]
    [InlineData("http://app.example.com", true)]
    [InlineData("https://app.example.com", false)]
    [InlineData("http://localhost:3000", false)]
    [InlineData("http://dev.localhost", false)]
    public void An_http_origin_off_loopback_is_unencrypted(string raw, bool unencrypted)
    {
        Assert.True(WebOrigin.TryParse(raw, out var origin, out _));
        Assert.Equal(unencrypted, origin.IsUnencrypted);
    }
}

/// <summary><c>SetProject</c> on the tenant context (spec 0012, "Request pipeline").</summary>
public sealed class SetProjectTests
{
    [Fact]
    public void The_project_is_set_once_after_the_caller_and_never_changes_the_organization()
    {
        var holder = new TenantContextHolder();
        Assert.Throws<InvalidOperationException>(() => holder.SetProject(ProjectId.New()));

        var organization = OrganizationId.New();
        holder.Set(new Actor(ActorType.Account, Guid.CreateVersion7(), "a"), organization);
        var project = ProjectId.New();
        holder.SetProject(project);

        Assert.Equal(project, holder.ProjectId);
        Assert.Equal(organization, holder.OrganizationId);
        Assert.Throws<InvalidOperationException>(() => holder.SetProject(ProjectId.New()));
    }
}
