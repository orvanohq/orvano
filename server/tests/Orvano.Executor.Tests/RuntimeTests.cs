using Orvano.Executor.Tests.Support;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>An unknown runtime is never replaced by another (spec 0053, AC-10).</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class RuntimeTests(SandboxEnvironment sandbox)
{
    [Fact]
    public async Task An_unknown_runtime_is_reported_and_every_build_and_run_answers_runtime_unavailable()
    {
        await using var executor = await sandbox.StartExtraExecutorAsync(SandboxEnvironment.NoRuntimeInstance, "10.216.0.0/16",
            new Dictionary<string, string> { ["Executor__Sandbox__Runtime"] = "orvano-no-such-runtime" }, waitReady: false);
        try
        {
            var client = sandbox.ClientFor(executor);
            var status = await client.GetStatusAsync(Cancel);
            using var source = SandboxEnvironment.ProbeSource();
            var project = ProjectId.New().ToString();

            Assert.True(status.Docker.Reachable);
            Assert.Equal("orvano-no-such-runtime", status.Runtime.Name);
            Assert.False(status.Runtime.Available);
            Assert.False(status.Ready);
            Assert.Equal("sandbox.runtime_unavailable", await ProblemAsync(() => client.BuildAsync(
                new SandboxBuildRequest(project, "b", SandboxEnvironment.BaseImage, ["true"], ["true"], null), source, null, Cancel)));
            Assert.Equal("sandbox.runtime_unavailable", await ProblemAsync(() =>
                client.InvokeAsync(sandbox.Invocation("/", projectId: project, key: NewKey()), Cancel)));
            Assert.Empty(await DockerCli.ListAsync("container", $"label=orvano.instance={SandboxEnvironment.NoRuntimeInstance}"));
        }
        finally
        {
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.NoRuntimeInstance);
        }
    }

    [Fact]
    public async Task The_executor_refuses_to_start_with_the_docker_socket_in_its_file_system()
    {
        var socket = Path.Combine(Path.GetTempPath(), $"orvano-fake-docker-{Guid.NewGuid():N}.sock");
        await File.WriteAllTextAsync(socket, "", Cancel);
        try
        {
            var (exit, output, error) = await RunExecutorAsync(["-v", $"{socket}:/var/run/docker.sock:ro"], SettingsWith());

            Assert.Equal(1, exit);
            Assert.Contains("/var/run/docker.sock exists", output + error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(socket);
        }
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("tcp://docker-guard:2375")]
    public async Task A_docker_url_that_is_not_http_stops_the_executor_naming_the_setting(string url)
    {
        var (exit, output, error) = await RunExecutorAsync([], SettingsWith(("Executor__Docker__Url", url)));

        Assert.Equal(1, exit);
        Assert.Contains("Docker:Url", output + error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_short_token_stops_the_executor_naming_the_setting()
    {
        var (exit, output, error) = await RunExecutorAsync([], SettingsWith(("Executor__Token", "too-short")));

        Assert.Equal(1, exit);
        Assert.Contains("Token", output + error, StringComparison.Ordinal);
        Assert.DoesNotContain("too-short", output + error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Executor:Sandbox:MaxContainers", "Executor__Sandbox__MaxContainers", "fifty", "")]
    [InlineData("Telemetry:Metrics:CardinalityLimit", "Telemetry__Metrics__CardinalityLimit", "many", "docker-guard")]
    public async Task A_setting_that_is_not_a_number_stops_the_process_naming_the_setting(string named, string name, string value, string argument)
    {
        // Left unhandled, it would end with SIGABRT (134), which a container's PID 1 does not die from.
        var (exit, output, error) = await RunExecutorAsync([], SettingsWith((name, value)), argument.Length > 0 ? [argument] : []);

        Assert.True(exit == 1, $"Exit {exit}: {error}");
        Assert.Contains(named, output + error, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> SettingsWith(params (string Name, string Value)[] changes)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Executor__Token"] = new string('t', 40),
            ["Executor__Sandbox__Instance"] = SandboxEnvironment.NoRuntimeInstance,
            ["Executor__Sandbox__SubnetPool"] = "10.216.0.0/16",
        };
        foreach (var (name, value) in changes)
        {
            settings[name] = value;
        }

        return settings;
    }

    /// <summary>Runs the executor once, on no network, and answers how it exited.</summary>
    private static async Task<(int ExitCode, string Output, string Error)> RunExecutorAsync(
        string[] extra, Dictionary<string, string> settings, string[]? arguments = null)
    {
        var args = new List<string> { "run", "--rm", "--network", "none", "--read-only", "--tmpfs", "/tmp",
            "-v", $"{SandboxEnvironment.ExecutorBinaries()}:/app:ro", "-w", "/app", "--entrypoint", "dotnet" };
        args.AddRange(extra);
        foreach (var (name, value) in settings)
        {
            args.AddRange(["-e", $"{name}={value}"]);
        }

        args.AddRange([SandboxEnvironment.ExecutorBaseImage, "/app/Orvano.Executor.dll", .. arguments ?? []]);
        return await DockerCli.RunAsync([.. args]);
    }
}
