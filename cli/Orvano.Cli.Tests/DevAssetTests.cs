using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Dev;

namespace Orvano.Cli.Tests;

/// <summary>
/// The files <c>orvano dev</c> runs (spec 0059): the embedded copies match the repo (AC-13), the dev layer publishes
/// only on loopback (AC-9), and the production files carry no dev setting (AC-12).
/// </summary>
public sealed partial class DevAssetTests
{
    private static readonly string Repo = FindRepo();

    private static string FindRepo()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The tests run outside the repo.");
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Repo, .. path]));

    [Fact]
    public void The_embedded_files_equal_the_repo_files()
    {
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", "compose.yaml")), DevAssets.Compose);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", "dev", "compose.dev.yaml")), DevAssets.DevCompose);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repo, "deploy", "dev", "Caddyfile")), DevAssets.Caddyfile);
    }

    [Theory]
    [InlineData("compose.yaml")]
    [InlineData("Caddyfile")]
    [InlineData(".env.example")]
    public void The_production_files_carry_no_dev_setting(string file)
    {
        var text = Read("deploy", file);

        foreach (var dev in new[] { "mailpit", "Api__LocalDev", "/mail", "auto_https", "ORVANO_DEV_", "ORVANO_SANDBOX_INSTANCE" })
        {
            Assert.DoesNotContain(dev, text, StringComparison.OrdinalIgnoreCase);
        }

        // A 127.0.0.1 inside a health check is fine; a port published on it is not.
        Assert.DoesNotMatch(PublishedOnLoopback(), text);
    }

    [Fact]
    public void The_dev_layer_publishes_only_caddy_and_only_on_loopback()
    {
        var text = Read("deploy", "dev", "compose.dev.yaml");

        var ports = Regex.Matches(text, @"^\s+ports:", RegexOptions.Multiline);
        Assert.Single(ports);
        Assert.Contains("ports: !override", text, StringComparison.Ordinal);
        Assert.Contains("- \"127.0.0.1:${ORVANO_DEV_PORT:?ORVANO_DEV_PORT is required}:80\"", text, StringComparison.Ordinal);
        Assert.Contains("Api__LocalDev: \"true\"", text, StringComparison.Ordinal);
        Assert.Contains("Executor__Sandbox__Instance: ${ORVANO_SANDBOX_INSTANCE:?", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_dev_caddyfile_serves_only_loopback_names_over_plain_http()
    {
        var text = Read("deploy", "dev", "Caddyfile");

        Assert.Contains("auto_https off", text, StringComparison.Ordinal);
        Assert.Contains("@elsewhere not host localhost *.localhost 127.0.0.1 ::1 [::1]", text, StringComparison.Ordinal);
        Assert.Contains("respond @elsewhere", text, StringComparison.Ordinal);
        Assert.Contains("421", text, StringComparison.Ordinal);
        Assert.Contains("reverse_proxy /mail/* mailpit:8025", text, StringComparison.Ordinal);

        // Caddy runs respond after handle and reverse_proxy in its own order, so the refusal works only inside a route
        // block, written before every proxy (the smoke test proves it on a real Caddy).
        var route = text.IndexOf("route {", StringComparison.Ordinal);
        var refusal = text.IndexOf("respond @elsewhere", StringComparison.Ordinal);
        Assert.True(route >= 0 && route < refusal, "The 421 must sit inside a route block.");
        Assert.True(refusal < text.IndexOf("reverse_proxy", StringComparison.Ordinal), "The 421 must come before every proxy.");
    }

    [Fact]
    public void Every_pool_is_inside_10_214_to_10_245_and_never_the_production_one()
    {
        Assert.Equal(32, DevStack.SandboxPools.Count);
        Assert.Equal("10.214.0.0/16", DevStack.SandboxPools[0]);
        Assert.Equal("10.245.0.0/16", DevStack.SandboxPools[^1]);
        Assert.DoesNotContain("10.213.0.0/16", DevStack.SandboxPools);
    }

    // A list item that publishes on loopback, such as - "127.0.0.1:7480:80".
    [GeneratedRegex(@"^\s*-\s*[""']?127\.0\.0\.1:", RegexOptions.Multiline)]
    private static partial Regex PublishedOnLoopback();
}
