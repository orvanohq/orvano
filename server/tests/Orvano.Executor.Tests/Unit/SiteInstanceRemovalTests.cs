using Orvano.Executor.Api;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>Every container the pool lets go of is removed from Docker too (spec 0053, AC-6 and AC-11; spec 0082, AC-10).</summary>
public sealed class SiteInstanceRemovalTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_instance_drained_by_a_refused_request_is_removed_by_the_reaper()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello(), change: s => s.Sandbox.MaxTotalMemoryMb = 512);
        await sandbox.SiteAsync(Cancel);
        Assert.Single(sandbox.Docker.Running);

        Assert.Throws<SandboxBusyException>(() =>
            sandbox.Pool.AcquireSite(FakeSandbox.Project, FakeSandbox.Image, FakeSandbox.SiteKey, "another warm key", 1024, 1, 8));
        Assert.Equal((1, 0), sandbox.Pool.Counts());

        await sandbox.ReapAsync(Cancel);
        Assert.Empty(sandbox.Docker.Running);
        Assert.Equal((0, 0), sandbox.Pool.Counts());
    }

    [Fact]
    public async Task A_site_instance_whose_project_is_purged_while_it_starts_is_removed()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.BeforeCreate = sandbox.PurgeAsync;

        var refused = await Record.ExceptionAsync(() => sandbox.SiteAsync(Cancel));

        Assert.Empty(sandbox.Docker.Running);
        Assert.Equal((0, 0), sandbox.Pool.Counts());
        Assert.Equal(SandboxErrors.StartFailed, Assert.IsType<SandboxProblemException>(refused).Error);
    }

    [Fact]
    public async Task A_function_container_whose_project_is_purged_while_it_starts_is_removed()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.BeforeCreate = sandbox.PurgeAsync;

        await sandbox.InvokeAsync(Cancel);

        Assert.Empty(sandbox.Docker.Running);
        Assert.Equal((0, 0), sandbox.Pool.Counts());
    }
}
