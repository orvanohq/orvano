using Orvano.Executor.Tests.Support;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>Startup cleanup, the reaper and the project purge (spec 0053, AC-11 and AC-3).</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class CleanupTests(SandboxEnvironment sandbox)
{
    private const string Extra = SandboxEnvironment.ExtraInstance;
    private const string Other = SandboxEnvironment.OtherInstance;

    [Fact]
    public async Task At_start_the_executor_removes_its_own_instance_leftovers_and_nothing_else_then_reaps_idle_ones()
    {
        await SandboxEnvironment.RemoveLeftoversAsync(Extra);
        var ownNetwork = await PlantNetworkAsync(Extra);
        var ownContainer = await PlantContainerAsync(Extra, ownNetwork);
        var otherNetwork = await PlantNetworkAsync(Other);
        var otherContainer = await PlantContainerAsync(Other, otherNetwork);
        await using var executor = await sandbox.StartExtraExecutorAsync(Extra, "10.215.0.0/16", new Dictionary<string, string>
        {
            ["Executor__Sandbox__IdleTimeout"] = "00:00:05",
            ["Executor__Sandbox__ReaperInterval"] = "00:00:01",
        });
        try
        {
            // Status does not wait for the cleanup; builds and invocations do.
            Assert.True(await GoneWithinAsync("container", ownContainer, TimeSpan.FromSeconds(20)));
            Assert.True(await GoneWithinAsync("network", ownNetwork, TimeSpan.FromSeconds(20)));
            Assert.True(await ExistsAsync("container", otherContainer));
            Assert.True(await ExistsAsync("network", otherNetwork));

            var client = sandbox.ClientFor(executor);
            var project = ProjectId.New().ToString();
            using var source = SandboxEnvironment.ProbeSource();
            var build = await client.BuildAsync(new SandboxBuildRequest(project, "reaped", SandboxEnvironment.BaseImage, ["true"],
                ["node", "/workspace/server.js"], null), source, null, Cancel);
            var run = await client.InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: build.ImageId, key: NewKey()), Cancel);
            var container = $"orvano-sb-{Extra}-{run.SandboxId}";
            var network = $"orvano-sb-{Extra}-n-{project}";
            Assert.True(await ExistsAsync("container", container));

            Assert.True(await GoneWithinAsync("container", container, TimeSpan.FromSeconds(30)), "the idle container was not reaped");
            Assert.True(await GoneWithinAsync("network", network, TimeSpan.FromSeconds(30)), "the idle network was not reaped");
            Assert.True(await ExistsAsync("image", $"orvano-sb-img/{Extra}/{project}:reaped"), "the reaper must keep images");
        }
        finally
        {
            await SandboxEnvironment.RemoveLeftoversAsync(Other);
            await SandboxEnvironment.RemoveLeftoversAsync(Extra);
        }
    }

    [Fact]
    public async Task Forgetting_a_project_removes_its_containers_images_and_network_and_is_repeatable()
    {
        var project = ProjectId.New().ToString();
        var image = await sandbox.BuildProbeAsync(project, "forgotten");
        var run = await sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: image, key: NewKey()), Cancel);
        var status = await sandbox.Client().GetStatusAsync(Cancel);

        await sandbox.Client().ForgetProjectAsync(project, Cancel);
        await sandbox.Client().ForgetProjectAsync(project, Cancel);

        Assert.False(await ExistsAsync("container", $"orvano-sb-{SandboxEnvironment.Instance}-{run.SandboxId}"));
        Assert.False(await ExistsAsync("network", $"orvano-sb-{SandboxEnvironment.Instance}-n-{project}"));
        Assert.Empty(await DockerCli.ListAsync("image", $"label=orvano.project={project}"));
        Assert.True((await sandbox.Client().GetStatusAsync(Cancel)).Networks < status.Networks);
        Assert.Equal("sandbox.image_not_found", await ProblemAsync(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: image, key: NewKey()), Cancel)));
    }

    [Fact]
    public async Task A_call_running_when_its_project_is_purged_ends_as_crashed_not_out_of_memory()
    {
        // The purge's force remove kills the function with SIGKILL, the same exit (137) an out of memory kill Docker did
        // not flag ends with (ContainerDeath); the purge takes the container out of the pool first, so it reads crashed.
        var project = ProjectId.New().ToString();
        var image = await sandbox.BuildProbeAsync(project, "purged");
        var call = sandbox.Client().InvokeAsync(sandbox.Invocation("/sleep?ms=20000", projectId: project, imageId: image, key: NewKey(),
            limits: new SandboxLimits(128, 0.5, 30000, 4)), Cancel);
        await WaitBusyAsync(project);

        await sandbox.Client().ForgetProjectAsync(project, Cancel);

        Assert.Equal(SandboxOutcome.Crashed, (await call).Outcome);
    }

    [Fact]
    public async Task A_purge_leaves_other_projects_running()
    {
        var gone = ProjectId.New().ToString();
        var stays = sandbox.ProbeProjectId;
        var warm = await sandbox.ProbeAsync("/", key: "stays-warm");
        _ = await sandbox.BuildProbeAsync(gone, "gone");

        await sandbox.Client().ForgetProjectAsync(gone, Cancel);

        var again = await sandbox.ProbeAsync("/", key: "stays-warm");
        Assert.Equal(warm.SandboxId, again.SandboxId);
        Assert.False(again.ColdStart);
        Assert.NotEmpty(await DockerCli.ListAsync("image", $"label=orvano.project={stays}"));
    }

    private static async Task<string> PlantNetworkAsync(string instance)
    {
        var name = $"orvano-sb-{instance}-n-{ProjectId.New()}";
        await DockerCli.OutputAsync("network", "create", "--internal", "--label", "orvano.sandbox=network", "--label", $"orvano.instance={instance}", name);
        return name;
    }

    private static async Task<string> PlantContainerAsync(string instance, string network)
    {
        var name = $"orvano-sb-{instance}-r-{Guid.NewGuid().ToString("N")[..12]}";
        await DockerCli.OutputAsync("run", "-d", "--name", name, "--network", network, "--label", "orvano.sandbox=run",
            "--label", $"orvano.instance={instance}", SandboxEnvironment.BaseImage, "sleep", "600");
        return name;
    }

    /// <summary>Waits until the project's run container answers its call (the probe's own start line is past).</summary>
    private static async Task WaitBusyAsync(string project)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var running = await DockerCli.ListAsync("container", $"label=orvano.project={project}", "status=running");
            if (running.Count > 0)
            {
                // The call reaches the function a moment after the container starts; the sleep lasts 20 seconds.
                await Task.Delay(1500, Cancel);
                return;
            }

            await Task.Delay(100, Cancel);
        }

        throw new TimeoutException($"no running container for {project}");
    }

    private static async Task<bool> ExistsAsync(string kind, string name) =>
        (await DockerCli.RunAsync(kind, "inspect", name)).ExitCode == 0;

    private static async Task<bool> GoneWithinAsync(string kind, string name, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            if (!await ExistsAsync(kind, name))
            {
                return true;
            }

            await Task.Delay(500, Cancel);
        }

        return false;
    }
}
