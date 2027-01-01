using Orvano.Cli.Commands.Sites;
using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano sites deploy</c> (spec 0076, AC-15; spec 0082, AC-16 for Next.js sites).</summary>
public sealed class SiteTests : IDisposable
{
    private const string DeploymentId = "sdp_01jf0000000000000000000000";
    private const string Path = "/v1/sites/blog/deployments";
    private const string ShopPath = "/v1/sites/shop/deployments";

    private readonly TestCli _cli = new();

    public SiteTests()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/sites/blog", 200, Site("blog", "static"));
        _cli.Api.On(HttpMethod.Get, "/v1/sites/shop", 200, Site("shop", "nextjs"));
    }

    private static string Site(string name, string framework) => $$"""
        {"id":"sit_01jf0000000000000000000000","name":"{{name}}","framework":"{{framework}}","url":"https://{{name}}.sites.example.com"}
        """;

    private static string NextDeployment(string status, string? failure = null) => $$"""
        {"id":"{{DeploymentId}}","site_id":"sit_01jf0000000000000000000000","site":"shop","url":"https://01jf0000000000000000000000--shop.sites.example.com",
         "production":{{(status == "ready" ? "true" : "false")}},"archive_format":"zip","file_count":0,"total_bytes":40,"fallback":null,
         "kind":"nextjs","status":"{{status}}","failure":{{failure ?? "null"}},
         "created_by":{"type":"account","id":"acc_01jf0000000000000000000000"},"created_at":"2026-12-14T12:00:00Z"}
        """;

    private string NextFolder(bool standalone = true)
    {
        var folder = System.IO.Path.Combine(_cli.Work, "shop");
        foreach (var sub in new[] { "app", ".next/cache", "node_modules/next", ".git" })
        {
            Directory.CreateDirectory(System.IO.Path.Combine(folder, sub));
        }

        File.WriteAllText(System.IO.Path.Combine(folder, "package.json"), "{\"name\":\"shop\"}");
        File.WriteAllText(System.IO.Path.Combine(folder, "next.config.mjs"), standalone ? "export default { output: 'standalone' };" : "export default {};");
        File.WriteAllText(System.IO.Path.Combine(folder, "app", "page.js"), "export default () => null;");
        File.WriteAllText(System.IO.Path.Combine(folder, ".env"), "PUBLIC=1");
        File.WriteAllText(System.IO.Path.Combine(folder, ".env.production.local"), "SECRET=1");
        File.WriteAllText(System.IO.Path.Combine(folder, ".next", "cache", "x"), "junk");
        File.WriteAllText(System.IO.Path.Combine(folder, "node_modules", "next", "index.js"), "junk");
        return folder;
    }

    private const string LogPage = """
        {"lines":[{"seq":1,"stream":"stdout","text":"Creating an optimized production build","at":"2026-12-14T12:00:01Z"},
                  {"seq":2,"stream":"system","text":"build succeeded","at":"2026-12-14T12:00:02Z"}],"next_after":2,"done":true,"truncated":false}
        """;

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

    [Fact]
    public async Task Deploy_of_a_next_site_uploads_its_source_follows_the_build_and_prints_production_once_ready()
    {
        _cli.SignIn();
        _cli.Link();
        NextFolder();
        _cli.Api.On(HttpMethod.Post, ShopPath + "?promote=true", 201, NextDeployment("queued"));
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}/logs?after=0&limit=1000&wait=20", 200, LogPage);
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}", 200, NextDeployment("ready"));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop", "--prod"));

        Assert.Contains("Creating an optimized production build", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("orvano: build succeeded", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("standalone", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Built {DeploymentId}: ready.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Production: https://shop.sites.example.com", _cli.Out, StringComparison.Ordinal);
    }

    // Spec 0031, AC-7: a dependency's build output may hold anything.
    [Fact]
    public async Task A_site_build_line_reaches_the_terminal_with_no_control_character()
    {
        _cli.SignIn();
        _cli.Link();
        NextFolder();
        _cli.Api.On(HttpMethod.Post, ShopPath, 201, NextDeployment("queued"));
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}/logs?after=0&limit=1000&wait=20", 200,
            LogPage.Replace("Creating an", "Creating\\t\\u001b[2Jan", StringComparison.Ordinal));
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}", 200, NextDeployment("ready"));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop"));

        Assert.Contains("Creating\t\\u001B[2Jan optimized production build", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', _cli.Error);
    }

    [Fact]
    public async Task Deploy_of_a_next_site_leaves_out_build_output_dependencies_and_local_env_files()
    {
        _cli.SignIn();
        _cli.Link();
        NextFolder(standalone: false);
        _cli.Api.On(HttpMethod.Post, ShopPath, 201, NextDeployment("queued"));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop", "--no-wait", "--json"));

        Assert.Equal([".env", "app/page.js", "next.config.mjs", "package.json"], _cli.OutJson["files"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.Contains("/logs", StringComparison.Ordinal));

        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop", "--no-wait"));
        Assert.Contains("output: 'standalone'", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Uploaded {DeploymentId}: its build is queued.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_next_build_exits_1_with_its_reason()
    {
        _cli.SignIn();
        _cli.Link();
        NextFolder();
        _cli.Api.On(HttpMethod.Post, ShopPath, 201, NextDeployment("queued"));
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}/logs?after=0&limit=1000&wait=20", 200, LogPage);
        _cli.Api.On(HttpMethod.Get, $"{ShopPath}/{DeploymentId}", 200, NextDeployment("failed", """{"reason":"exit_code","exit_code":1}"""));

        Assert.Equal(1, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop", "--json"));

        Assert.Equal("cli.build_failed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("exit_code (exit code 1)", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_next_site_takes_no_fallback_and_a_static_site_warns_about_a_next_source()
    {
        _cli.SignIn();
        _cli.Link();
        NextFolder();

        Assert.Equal(2, await _cli.RunAsync("sites", "deploy", "shop", "--site", "shop", "--spa", "--json"));
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Post);

        _cli.Api.On(HttpMethod.Post, Path, 201, Deployment(production: false));
        Assert.Equal(0, await _cli.RunAsync("sites", "deploy", "shop", "--site", "blog"));
        Assert.Contains("looks like a Next.js source", _cli.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".env.local", true)]
    [InlineData(".env.production.local", true)]
    [InlineData(".env", false)]
    [InlineData(".env.production", false)]
    [InlineData("notes.local", false)]
    public void Local_env_files_stay_on_your_machine(string name, bool skipped) => Assert.Equal(skipped, SiteCommands.IsLocalEnv(name));

    [Theory]
    [InlineData("https://01jf--blog.sites.example.com", "blog", "https://blog.sites.example.com")]
    [InlineData("http://01jf--my-site.sites.localhost:8080", "my-site", "http://my-site.sites.localhost:8080")]
    [InlineData("https://blog.sites.example.com", "blog", null)]
    public void The_production_address_comes_from_the_preview_one(string preview, string site, string? expected) =>
        Assert.Equal(expected, SiteCommands.ProductionUrl(preview, site));
}
