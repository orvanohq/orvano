using System.Net;
using Microsoft.Extensions.Configuration;
using Orvano.Executor.Sandbox;
using Orvano.Infrastructure.Executor;
using Orvano.Modules.Functions.Commands;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The executor's and orvano's settings checks (spec 0053, AC-1 and AC-2), and the subnet pool.</summary>
public sealed class SettingsTests
{
    [Fact]
    public void The_defaults_with_a_token_pass() => Assert.Empty(ExecutorSettingsValidator.Check(Settings.Make()));

    // Spec 0082, AC-14: the build allowlist is spec 0053's registries plus the two hosts next/font/google downloads
    // from at build time; runs keep their own list.
    [Fact]
    public void The_build_hosts_default_to_the_registries_and_the_font_hosts() =>
        Assert.Equal(["registry.npmjs.org", "pub.dev", "storage.googleapis.com", "api.nuget.org", "globalcdn.nuget.org", "fonts.googleapis.com", "fonts.gstatic.com"],
            new ExecutorSettings().Egress.BuildHostList);

    [Fact]
    public void An_api_upstream_of_orvano_passes() =>
        Assert.Empty(ExecutorSettingsValidator.Check(Settings.Make(s => s.Egress.ApiUpstream = "http://orvano:8080")));

    [Theory]
    [InlineData("Token", "")]
    [InlineData("Token", "short")]
    [InlineData("Token", "has a space in it 0123456789abcdefghij")]
    [InlineData("Docker:Url", "unix:///var/run/docker.sock")]
    [InlineData("Docker:Url", "/var/run/docker.sock")]
    [InlineData("Docker:Url", "http://docker-guard:2375/v1.44")]
    [InlineData("Sandbox:Instance", "Main")]
    [InlineData("Sandbox:Instance", "")]
    [InlineData("Sandbox:Runtime", "runsc; rm -rf /")]
    [InlineData("Sandbox:SubnetPool", "10.213.0.0")]
    [InlineData("Sandbox:SubnetPool", "fd00::/64")]
    [InlineData("Sandbox:SubnetPool", "127.0.0.0/8")]
    [InlineData("Sandbox:SubnetPool", "169.254.0.0/16")]
    [InlineData("Sandbox:SubnetPool", "100.64.0.0/16")]
    [InlineData("Sandbox:SubnetPool", "172.0.0.0/8")]
    [InlineData("Builds:DiskQuota", "on")]
    [InlineData("Builds:DiskQuota", "")]
    [InlineData("Builds:BaseImages", "node:22-alpine,not a ref")]
    [InlineData("Builds:RuntimeRegistry", "")]
    [InlineData("Builds:RuntimeRegistry", "localhost:5000/orvano")]
    [InlineData("Builds:RuntimeRegistry", "ghcr.io/orvanohq:tag")]
    [InlineData("Builds:RuntimeRegistry", "GHCR.io/orvanohq")]
    [InlineData("Egress:RunHosts", "ex*.com")]
    [InlineData("Egress:Ports", "80,0")]
    [InlineData("Egress:Ports", "80,http")]
    [InlineData("Egress:AllowPrivate", "10.0.0.0")]
    [InlineData("Egress:ApiHost", "")]
    [InlineData("Egress:ApiHost", "Orvano.Internal")]
    [InlineData("Egress:ApiHost", "orvano.internal.")]
    [InlineData("Egress:ApiHost", "10.0.0.1")]
    [InlineData("Egress:ApiUpstream", "orvano:8080")]
    [InlineData("Egress:ApiUpstream", "https://orvano:8443")]
    [InlineData("Egress:ApiUpstream", "http://orvano:8080/api")]
    [InlineData("Egress:ApiUpstream", "http://user:pass@orvano:8080")]
    [InlineData("Egress:ApiUpstream", "http://orvano:8080/?a=1")]
    [InlineData("Sandbox:LogSettleTimeout", "00:00:00.010")]
    [InlineData("Sandbox:MaxCallLogBytes", "100")]
    [InlineData("Sandbox:MaxLogLineBytes", "100")]
    public void A_bad_setting_is_refused_naming_it(string setting, string value)
    {
        var errors = ExecutorSettingsValidator.Check(Settings.Make(s => Set(s, setting, value)));

        Assert.Contains(errors, e => e.Contains($"Executor:{setting}", StringComparison.Ordinal));
    }

    [Fact]
    public void Empty_base_images_allow_exactly_the_three_runtime_images_of_this_release()
    {
        var settings = Settings.Make(s => s.Builds.RuntimeRegistry = "registry.example.com/team");
        var version = Orvano.Wire.Functions.FunctionRuntimes.ReleaseVersion;

        Assert.Equal(
            [$"registry.example.com/team/orvano-runtime-node22:{version}", $"registry.example.com/team/orvano-runtime-dart3:{version}",
                $"registry.example.com/team/orvano-runtime-dotnet10:{version}"],
            settings.Builds.BaseImageList);
        Assert.DoesNotContain('+', version);
    }

    [Fact]
    public void Set_base_images_replace_the_runtime_images()
    {
        var settings = Settings.Make(s => s.Builds.BaseImages = "node:22-alpine");

        Assert.Equal(["node:22-alpine"], settings.Builds.BaseImageList);
    }

    [Fact]
    public void A_subnet_prefix_that_leaves_too_few_addresses_is_refused()
    {
        var errors = ExecutorSettingsValidator.Check(Settings.Make(s =>
        {
            s.Sandbox.SubnetPrefix = 28;
            s.Sandbox.MaxContainersPerProject = 12;
        }));

        Assert.Contains(errors, e => e.Contains("Executor:Sandbox:SubnetPrefix", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_subnet_prefix_is_refused_with_the_number_of_containers_a_network_really_takes()
    {
        static void Limits(ExecutorSettings s, int containers)
        {
            s.Sandbox.SubnetPrefix = 28;
            s.Sandbox.MaxContainersPerProject = containers;
            s.Builds.MaxConcurrent = 2;
        }

        using var sandbox = new FakeSandbox(FakeApp.Hello(), change: s => Limits(s, 10));
        var taken = 0;
        await Assert.ThrowsAsync<SandboxBusyException>(async () =>
        {
            for (; ; taken++)
            {
                await sandbox.Networks.LeaseAsync(FakeSandbox.Project, SandboxKind.Run, $"c{taken}", TestContext.Current.CancellationToken);
            }
        });

        var error = Assert.Single(ExecutorSettingsValidator.Check(Settings.Make(s => Limits(s, 12))));
        Assert.Contains($"leaves {taken} addresses", error, StringComparison.Ordinal);
        Assert.Empty(ExecutorSettingsValidator.Check(Settings.Make(s => Limits(s, 11))));
    }

    [Fact]
    public void A_list_setting_replaces_its_default_instead_of_adding_to_it()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Executor:Egress:RunHosts"] = "api.example.com, *.example.org",
        }).Build();
        var settings = configuration.GetSection("Executor").Get<ExecutorSettings>()!;

        Assert.Equal(["api.example.com", "*.example.org"], settings.Egress.RunHostList);
    }

    [Fact]
    public void The_subnet_pool_hands_out_the_first_free_block()
    {
        var pool = SubnetPool.Parse("10.213.0.0/16");

        Assert.Equal(IPNetwork.Parse("10.213.0.0/24"), pool.FirstFree(24, []));
        Assert.Equal(IPNetwork.Parse("10.213.2.0/24"), pool.FirstFree(24, [IPNetwork.Parse("10.213.0.0/23")]));
        Assert.Equal(IPNetwork.Parse("10.213.1.0/24"), pool.FirstFree(24, [IPNetwork.Parse("10.213.0.0/24"), IPNetwork.Parse("172.17.0.0/16")]));
        Assert.Null(SubnetPool.Parse("10.213.0.0/24").FirstFree(24, [IPNetwork.Parse("10.0.0.0/8")]));
        Assert.Equal(IPAddress.Parse("10.213.0.2"), SubnetPool.HostAt(IPNetwork.Parse("10.213.0.0/24"), 2));
    }

    [Theory]
    [InlineData("", "test-executor-token-0123456789abcdefghijklmnop", 2)]
    [InlineData("http://orvano-executor:8080", "short", 2)]
    [InlineData("http://127.0.0.1:1", "test-executor-token-0123456789abcdefghijklmnop", 1)]
    public async Task The_status_command_names_a_bad_setting_or_an_unreachable_executor(string url, string token, int exit)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Executor:BaseUrl"] = url,
            ["Executor:Token"] = token,
        }).Build();
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(exit, await ExecutorCommands.RunAsync(["executor", "status"], configuration, output, error, TestContext.Current.CancellationToken));
        Assert.Contains(exit == 2 ? "Executor:" : "executor", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_status_command_refuses_other_words()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(2, await ExecutorCommands.RunAsync(["executor", "start"], new ConfigurationBuilder().Build(), output, error,
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://orvano-executor:8080", true)]
    [InlineData("https://executor.internal", false)]
    [InlineData("orvano-executor:8080", false)]
    [InlineData("ftp://executor", false)]
    public void The_executor_base_url_must_be_absolute_plain_http(string url, bool valid) =>
        Assert.Equal(valid, ExecutorOptions.HasValidBaseUrl(new ExecutorOptions { BaseUrl = url }));

    private static void Set(ExecutorSettings s, string setting, string value)
    {
        switch (setting)
        {
            case "Token": s.Token = value; break;
            case "Docker:Url": s.Docker.Url = value; break;
            case "Sandbox:Instance": s.Sandbox.Instance = value; break;
            case "Sandbox:Runtime": s.Sandbox.Runtime = value; break;
            case "Sandbox:SubnetPool": s.Sandbox.SubnetPool = value; break;
            case "Builds:DiskQuota": s.Builds.DiskQuota = value; break;
            case "Builds:BaseImages": s.Builds.BaseImages = value; break;
            case "Builds:RuntimeRegistry": s.Builds.RuntimeRegistry = value; break;
            case "Egress:RunHosts": s.Egress.RunHosts = value; break;
            case "Egress:Ports": s.Egress.Ports = value; break;
            case "Egress:AllowPrivate": s.Egress.AllowPrivate = value; break;
            case "Egress:ApiHost": s.Egress.ApiHost = value; break;
            case "Egress:ApiUpstream": s.Egress.ApiUpstream = value; break;
            case "Sandbox:LogSettleTimeout": s.Sandbox.LogSettleTimeout = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "Sandbox:MaxCallLogBytes": s.Sandbox.MaxCallLogBytes = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "Sandbox:MaxLogLineBytes": s.Sandbox.MaxLogLineBytes = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            default: throw new ArgumentOutOfRangeException(nameof(setting));
        }
    }
}
