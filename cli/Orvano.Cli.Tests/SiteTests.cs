using Orvano.Cli.Commands.Sites;
using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano sites deploy</c> (spec 0076, AC-15).</summary>
public sealed class SiteTests : IDisposable
{
    private const string DeploymentId = "sdp_01jf0000000000000000000000";
    private const string Path = "/v1/sites/blog/deployments";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Deployment(bool production) => $$"""
        {"id":"{{DeploymentId}}","site_id":"sit_01jf0000000000000000000000","site":"blog","url":"https://01jf0000000000000000000000--blog.sites.example.com",
         "production":{{(production ? "true" : "false")}},"archive_format":"zip","file_count":2,"total_bytes":40,"fallback":"index.html",
         "created_by":{"type":"account","id":"acc_01jf0000000000000000000000"},"created_at":"2026-12-14T12:00:00Z"}
        """;

    private string DistFolder()
    {
        var folder = System.IO.Path.Combine(_cli.Work, "dist");
        Directory.CreateDirectory(System.IO.Path.Combine(folder, "assets"));
        Directory.CreateDirectory(System.IO.Path.Combine(folder, "node_modules", "x"));
        File.WriteAllText(System.IO.Path.Combine(folder, "index.html"), "<html>hi</html>");
        File.WriteAllText(System.IO.Path.Combine(folder, "assets", "app.js"), "1");
        File.WriteAllText(System.IO.Path.Combine(folder, ".DS_Store"), "junk");
        File.WriteAllText(System.IO.Path.Combine(folder, "node_modules", "x", "index.js"), "junk");
        return folder;
    }

    [Fact]
    public async Task Deploy_with_prod_and_spa_uploads_the_folder_and_prints_both_addresses()
    {
        _cli.SignIn();
        _cli.Link();
        DistFolder();
        _cli.Api.On(HttpMethod.Post, Path + "?promote=true&fallback=index.html", 201, Deployment(production: true));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "dist", "--site", "blog", "--prod", "--spa", "--json"));

        var sent = Assert.Single(_cli.Api.To(HttpMethod.Post, Path + "?promote=true&fallback=index.html"));
        Assert.StartsWith("multipart/form-data", sent.Header("Content-Type"), StringComparison.Ordinal);
        Assert.Contains("name=archive", sent.Body, StringComparison.Ordinal);
        Assert.Equal(["assets/app.js", "index.html"], _cli.OutJson["files"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.Equal(DeploymentId, _cli.OutJson["deployment"]!["id"]!.GetValue<string>());
        Assert.Equal("https://blog.sites.example.com", _cli.OutJson["production_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Deploy_without_prod_prints_the_id_and_preview_address()
    {
        _cli.SignIn();
        _cli.Link();
        DistFolder();
        _cli.Api.On(HttpMethod.Post, Path, 201, Deployment(production: false));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "dist", "--site", "blog"));

        Assert.Contains($"Deployed {DeploymentId}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Preview: https://01jf0000000000000000000000--blog.sites.example.com", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Production:", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_dry_run_sends_the_header_and_deploys_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        DistFolder();
        _cli.Api.On(HttpMethod.Post, Path + "?fallback=200.html", 200, Answers.DryRun(Deployment(production: false), 201));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "dist", "--site", "blog", "--fallback", "200.html", "--dry-run", "--json"));

        Assert.Equal("true", _cli.Api.To(HttpMethod.Post, Path + "?fallback=200.html")[0].Header("Orvano-Dry-Run"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Deploy_of_an_empty_or_missing_folder_is_invalid_and_uploads_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        Directory.CreateDirectory(System.IO.Path.Combine(_cli.Work, "empty", ".git"));

        Assert.Equal(6, await _cli.RunAsync("sites", "deploy", "empty", "--site", "blog", "--json"));
        Assert.Equal("cli.input_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(6, await _cli.RunAsync("sites", "deploy", "missing", "--site", "blog", "--json"));
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Spa_and_another_fallback_together_are_a_usage_error()
    {
        _cli.SignIn();
        _cli.Link();
        DistFolder();

        Assert.Equal(2, await _cli.RunAsync("sites", "deploy", "dist", "--site", "blog", "--spa", "--fallback", "app.html", "--json"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Theory]
    [InlineData("https://01jf--blog.sites.example.com", "blog", "https://blog.sites.example.com")]
    [InlineData("http://01jf--my-site.sites.localhost:8080", "my-site", "http://my-site.sites.localhost:8080")]
    [InlineData("https://blog.sites.example.com", "blog", null)]
    public void The_production_address_comes_from_the_preview_one(string preview, string site, string? expected) =>
        Assert.Equal(expected, SiteCommands.ProductionUrl(preview, site));
}
