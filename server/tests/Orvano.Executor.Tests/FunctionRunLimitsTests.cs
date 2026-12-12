using Orvano.Executor.Tests.Support;
using Orvano.Modules.Functions;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Invocations;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// Spec 0060, AC-11: the request the invoker builds (<see cref="InvocationPlan.Build"/>) against the real executor. The
/// limits hold on the container, the secrets are the environment, and switching deployments (a rollback) or changing a
/// secret is seen on the very next call.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class FunctionRunLimitsTests(SandboxEnvironment sandbox)
{
    private static readonly RunOptions Runs = new();

    private static SandboxInvocationRequest Plan(string project, string image, DeploymentId deployment, RunLimits limits, IReadOnlyDictionary<string, string> secrets,
        string pathAndQuery)
    {
        var parts = pathAndQuery.Split('?', 2);
        return InvocationPlan.Build(ProjectId.Parse(project, null), new InvocationTarget(FunctionId.New(), limits, deployment, BuildId.New(), image), secrets, Runs,
            new SandboxHttpRequest("GET", parts[0], parts.Length > 1 ? parts[1] : null, null, null));
    }

    private async Task<SandboxInvocationResult> CallAsync(string project, string image, DeploymentId deployment, string pathAndQuery,
        RunLimits? limits = null, IReadOnlyDictionary<string, string>? secrets = null) =>
        await sandbox.Client().InvokeAsync(Plan(project, image, deployment, limits ?? new RunLimits(15_000, 256, 4), secrets ?? new Dictionary<string, string>(),
            pathAndQuery), Cancel);

    /// <summary>The probe, started with <c>MARK</c> set, so a call can tell which image answered.</summary>
    private async Task<string> BuildMarkedAsync(string project, string mark)
    {
        using var source = SandboxEnvironment.ProbeSource();
        var result = await sandbox.Client().BuildAsync(
            new SandboxBuildRequest(project, "bld_" + mark, SandboxEnvironment.BaseImage, ["true"], ["env", "MARK=" + mark, "node", "/workspace/server.js"], null),
            source, null, Cancel);
        return result.ImageId ?? throw new InvalidOperationException($"build {mark} failed: {result.Reason}");
    }

    [Fact]
    public async Task Secrets_are_the_environment_and_a_rollback_or_a_changed_secret_is_seen_on_the_next_call()
    {
        var project = ProjectId.New().ToString();
        try
        {
            var earlier = await BuildMarkedAsync(project, "earlier");
            var later = await BuildMarkedAsync(project, "later");
            var (first, second) = (DeploymentId.New(), DeploymentId.New());
            var secrets = new Dictionary<string, string> { ["STRIPE_KEY"] = "sk_one", ["OTHER"] = "x" };

            var env = Body(await CallAsync(project, earlier, first, "/env", secrets: secrets));
            Assert.Equal(("earlier", "sk_one", "x"), (env.GetProperty("MARK").GetString(), env.GetProperty("STRIPE_KEY").GetString(), env.GetProperty("OTHER").GetString()));
            Assert.Equal(["ORVANO_SANDBOX"], env.EnumerateObject().Select(p => p.Name).Where(n => n.StartsWith("ORVANO_", StringComparison.OrdinalIgnoreCase)));

            Assert.Equal("later", Body(await CallAsync(project, later, second, "/env", secrets: secrets)).GetProperty("MARK").GetString());
            // The rollback: the earlier deployment again, answered by the earlier image on the very next call.
            Assert.Equal("earlier", Body(await CallAsync(project, earlier, first, "/env", secrets: secrets)).GetProperty("MARK").GetString());

            // A changed secret: a new warm key, so a new container, never one holding the old value.
            var changed = await CallAsync(project, earlier, first, "/env", secrets: new Dictionary<string, string> { ["STRIPE_KEY"] = "sk_two" });
            Assert.True(changed.ColdStart);
            var seen = Body(changed);
            Assert.Equal("sk_two", seen.GetProperty("STRIPE_KEY").GetString());
            Assert.False(seen.TryGetProperty("OTHER", out _));
        }
        finally
        {
            await sandbox.Client().ForgetProjectAsync(project, Cancel);
        }
    }

    [Fact]
    public async Task The_timeout_memory_and_concurrency_limits_hold_on_the_container()
    {
        var project = sandbox.ProbeProjectId;
        var image = sandbox.ProbeImageId;

        var deployment = DeploymentId.New();
        var slow = await CallAsync(project, image, deployment, "/sleep?ms=5000", limits: new RunLimits(1_000, 256, 4));
        var next = await CallAsync(project, image, deployment, "/", limits: new RunLimits(1_000, 256, 4));
        Assert.Equal(SandboxOutcome.Timeout, slow.Outcome);
        Assert.True(next.ColdStart);

        var hungry = await CallAsync(project, image, DeploymentId.New(), "/alloc?mb=512", limits: new RunLimits(30_000, 128, 4));
        Assert.Equal(SandboxOutcome.OutOfMemory, hungry.Outcome);

        var single = DeploymentId.New();
        var limits = new RunLimits(15_000, 128, 1);
        var busy = CallAsync(project, image, single, "/sleep?ms=4000", limits: limits);
        await Task.Delay(1500, Cancel);
        Assert.Equal("sandbox.busy", await ProblemAsync(() => CallAsync(project, image, single, "/", limits: limits)));
        Assert.Equal(SandboxOutcome.Ok, (await busy).Outcome);
    }

    [Fact]
    public async Task A_stored_limit_past_the_instance_maximum_is_sent_lowered_and_the_executor_accepts_it()
    {
        var lowered = new RunOptions { MaxMemoryMb = 128 };
        var request = InvocationPlan.Build(ProjectId.Parse(sandbox.ProbeProjectId, null),
            new InvocationTarget(FunctionId.New(), new RunLimits(15_000, 2048, 4), DeploymentId.New(), BuildId.New(), sandbox.ProbeImageId),
            new Dictionary<string, string>(), lowered, new SandboxHttpRequest("GET", "/alloc", "mb=512", null, null));

        Assert.Equal(128, request.Limits.MemoryMb);
        Assert.Equal(SandboxOutcome.OutOfMemory, (await sandbox.Client().InvokeAsync(request, Cancel)).Outcome);
    }
}
