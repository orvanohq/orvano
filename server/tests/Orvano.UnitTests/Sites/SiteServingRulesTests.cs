using System.Text;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests.Sites;

/// <summary>Spec 0076, AC-2, AC-6, AC-9 and AC-10: the pure rules under the host branch: addresses, labels, names, paths and env text.</summary>
public sealed class SiteServingRulesTests
{
    private static SitesBase Base(string url)
    {
        Assert.True(SitesBase.TryParse(url, out var sites, out var reason), reason);
        return sites;
    }

    [Theory]
    [InlineData("https://sites.example.com")]
    [InlineData("https://sites.example.com/")]
    [InlineData("http://sites.localhost:7480")]
    [InlineData("http://sites.test.localhost")]
    public void A_good_base_url_parses(string url) => Base(url);

    [Theory]
    [InlineData("https://sites.example.com:443")]
    [InlineData("https://sites.example.com:443/")]
    [InlineData("https://sites.example.com.")]
    public void A_default_port_and_a_trailing_dot_change_nothing(string url)
    {
        var sites = Base(url);

        Assert.Equal("sites.example.com", sites.Host);
        Assert.Equal("https://shop.sites.example.com", sites.SiteUrl("shop"));
        Assert.Equal(new SiteLabel("shop", null), sites.Match("shop.sites.example.com"));
        Assert.True(sites.Overlaps("api.sites.example.com"));
    }

    [Theory]
    [InlineData("feature-login--shop.sites.example.com", "feature-login")]
    [InlineData("PR-7--shop.sites.example.com", "pr-7")]
    public void An_alias_host_matches_its_alias(string host, string alias) =>
        Assert.Equal(new SiteLabel("shop", null, alias), Base("https://sites.example.com").Match(host));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sites.example.com")]
    [InlineData("ftp://sites.example.com")]
    [InlineData("http://sites.example.com")]
    [InlineData("https://sites.example.com/path")]
    [InlineData("https://sites.example.com/?q=1")]
    [InlineData("https://sites.example.com:443/path")]
    [InlineData("https://sites.example.com:443?")]
    [InlineData("https://example.")]
    [InlineData("https://user@sites.example.com")]
    [InlineData("https://localhost")]
    [InlineData("https://127.0.0.1")]
    public void A_bad_base_url_is_refused_with_a_reason(string? url)
    {
        Assert.False(SitesBase.TryParse(url, out _, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Urls_follow_the_base()
    {
        var deployment = SiteDeploymentId.New();
        var id = deployment.ToString()["sdp_".Length..];
        Assert.Equal("https://shop.sites.example.com", Base("https://sites.example.com").SiteUrl("shop"));
        Assert.Equal($"http://{id}--shop.sites.localhost:7480", Base("http://sites.localhost:7480").DeploymentUrl("shop", deployment));
    }

    [Theory]
    [InlineData("shop.sites.example.com", "shop")]
    [InlineData("SHOP.Sites.Example.Com", "shop")]
    [InlineData("shop.sites.example.com.", "shop")]
    [InlineData("shop.sites.example.com:8443", "shop")]
    [InlineData("a1-b.sites.example.com", "a1-b")]
    public void A_production_host_matches(string host, string name) => Assert.Equal(new SiteLabel(name, null), Base("https://sites.example.com").Match(host));

    [Fact]
    public void A_preview_host_matches_its_deployment()
    {
        var deployment = SiteDeploymentId.New();
        var label = Base("https://sites.example.com").Match($"{deployment.ToString()["sdp_".Length..].ToUpperInvariant()}--shop.sites.example.com");
        Assert.Equal(new SiteLabel("shop", deployment), label);
        Assert.Equal(SiteLabel.PreviewLabel("shop", deployment), label!.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sites.example.com")]
    [InlineData(".sites.example.com")]
    [InlineData("a.shop.sites.example.com")]
    [InlineData("shop.othersites.example.com")]
    [InlineData("shopsites.example.com")]
    [InlineData("shop.sites.example.org")]
    [InlineData("example.com")]
    [InlineData("[::1]:80")]
    [InlineData("shop_x.sites.example.com")]
    [InlineData("-shop.sites.example.com")]
    [InlineData("shöp.sites.example.com")]
    [InlineData("no_pe--shop.sites.example.com")]
    [InlineData("pr-1--x--shop.sites.example.com")]
    [InlineData("01jf0000000000000000000000--Bad_Name.sites.example.com")]
    public void Any_other_host_does_not_match(string? host) => Assert.Null(Base("https://sites.example.com").Match(host));

    [Theory]
    [InlineData("sites.example.com", true)]
    [InlineData("example.com", false)]
    [InlineData("console.sites.example.com", true)]
    [InlineData("other.example.com", false)]
    public void Overlap_with_the_public_host_is_found(string publicHost, bool overlaps) =>
        Assert.Equal(overlaps, Base("https://sites.example.com").Overlaps(publicHost));

    [Theory]
    [InlineData("a", true)]
    [InlineData("my-shop-2", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz01234", false)]
    [InlineData("-a", false)]
    [InlineData("a-", false)]
    [InlineData("A", false)]
    [InlineData("a_b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Names_have_their_shape(string? name, bool valid) => Assert.Equal(valid, SiteNames.IsValid(name));

    [Fact]
    public void The_reserved_names_include_the_instance_hosts()
    {
        Assert.True(SiteNames.IsReserved("console"));
        Assert.True(SiteNames.IsReserved("www"));
        Assert.False(SiteNames.IsReserved("shop"));
    }

    private static readonly Dictionary<string, ManifestFile> Files = new(StringComparer.Ordinal)
    {
        ["index.html"] = new([1], 1),
        ["docs/index.html"] = new([2], 1),
        ["pricing.html"] = new([3], 1),
        ["assets/app.js"] = new([4], 1),
        ["A.txt"] = new([5], 1),
        ["404.html"] = new([6], 1),
    };

    [Theory]
    [InlineData("/", "index.html", 200)]
    [InlineData("/docs/", "docs/index.html", 200)]
    [InlineData("/assets/app.js", "assets/app.js", 200)]
    [InlineData("/pricing", "pricing.html", 200)]
    [InlineData("/A.txt", "A.txt", 200)]
    [InlineData("/a.txt", "404.html", 404)]
    [InlineData("/users/7", "index.html", 200)]
    [InlineData("/missing.js", "404.html", 404)]
    [InlineData("/assets/", "index.html", 200)]
    [InlineData("/../index.html", "404.html", 404)]
    [InlineData("/docs//", "404.html", 404)]
    [InlineData("//", "404.html", 404)]
    [InlineData("/./index.html", "404.html", 404)]
    [InlineData("/a\\b", "404.html", 404)]
    public void A_path_maps_to_a_file(string path, string file, int status)
    {
        var answer = Assert.IsType<PathAnswer.File>(SitePaths.Resolve(path, Files, "index.html"));
        Assert.Equal((file, status), (answer.Path, answer.Status));
    }

    [Fact]
    public void A_folder_without_its_slash_redirects_and_a_miss_without_fallback_or_404_page_is_not_found()
    {
        Assert.Equal("/docs/", Assert.IsType<PathAnswer.Redirect>(SitePaths.Resolve("/docs", Files, null)).Location);
        var bare = new Dictionary<string, ManifestFile>(StringComparer.Ordinal) { ["index.html"] = new([1], 1) };
        Assert.IsType<PathAnswer.NotFound>(SitePaths.Resolve("/users/7", bare, null));
        Assert.IsType<PathAnswer.NotFound>(SitePaths.Resolve("/users/7", bare, "200.html"));
    }

    [Theory]
    [InlineData("a.html", "text/html; charset=utf-8")]
    [InlineData("a.js", "text/javascript; charset=utf-8")]
    [InlineData("a.mjs", "text/javascript; charset=utf-8")]
    [InlineData("a.css", "text/css; charset=utf-8")]
    [InlineData("a.json", "application/json; charset=utf-8")]
    [InlineData("a.svg", "image/svg+xml; charset=utf-8")]
    [InlineData("site.webmanifest", "application/manifest+json; charset=utf-8")]
    [InlineData("a.wasm", "application/wasm")]
    [InlineData("a.woff2", "font/woff2")]
    [InlineData("a.avif", "image/avif")]
    [InlineData("a.png", "image/png")]
    [InlineData("a.unknownext", "application/octet-stream")]
    [InlineData("LICENSE", "application/octet-stream")]
    public void A_content_type_comes_from_the_extension(string path, string type) => Assert.Equal(type, SitePaths.ContentTypeOf(path));

    [Fact]
    public void The_env_text_is_ordered_escaped_and_tagged_by_its_content()
    {
        var values = new Dictionary<string, string> { ["Z"] = "</script>&", ["A"] = "1" };
        var production = SiteEnv.Texts(values, production: true);
        var preview = SiteEnv.Texts(values, production: false);

        Assert.Equal("{\"A\":\"1\",\"ORVANO_ENVIRONMENT\":\"production\",\"Z\":\"\\u003C/script\\u003E\\u0026\"}", Encoding.UTF8.GetString(production.Json));
        Assert.Equal($"window.__ORVANO_ENV__ = Object.freeze({Encoding.UTF8.GetString(production.Json)});\n", Encoding.UTF8.GetString(production.Script));
        Assert.NotEqual(production.JsonTag, preview.JsonTag);
        Assert.Equal(production.ScriptTag, SiteEnv.Texts(values, production: true).ScriptTag);
        Assert.StartsWith("\"", production.ScriptTag, StringComparison.Ordinal);
    }

    [Fact]
    public void The_env_limits_name_their_setting_and_the_name_never_the_value()
    {
        var limits = new SiteEnvOptions { MaxVars = 2, MaxBytes = 64 };
        Assert.Null(SiteEnv.Check(new Dictionary<string, string> { ["A"] = "1" }, "env_production", limits));
        Assert.Contains("Sites:Env:MaxVars", SiteEnv.Check(new Dictionary<string, string> { ["A"] = "1", ["B"] = "2", ["C"] = "3" }, "env_production", limits),
            StringComparison.Ordinal);
        var tooBig = SiteEnv.Check(new Dictionary<string, string> { ["A"] = new string('s', 100) }, "env_preview", limits);
        Assert.Contains("Sites:Env:MaxBytes", tooBig, StringComparison.Ordinal);
        Assert.DoesNotContain("sss", tooBig, StringComparison.Ordinal);
    }
}
