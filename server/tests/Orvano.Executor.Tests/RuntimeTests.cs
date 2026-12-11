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
}
