using System.Text.Json;
using Orvano.Executor.Api;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>A call that ends in any way nobody foresaw still gives its container's place back (spec 0053, AC-6).</summary>
public sealed class ContainerReturnTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static FakeApp Broken() => new(_ => throw new InvalidOperationException("nobody foresaw this"));

    [Fact]
    public async Task A_call_that_fails_unexpectedly_gives_its_container_back()
    {
        using var sandbox = new FakeSandbox(Broken());

        await Assert.ThrowsAsync<InvalidOperationException>(() => sandbox.InvokeAsync(Cancel));

        Assert.Equal((0, 0), sandbox.Pool.Counts());
        Assert.Empty(sandbox.Docker.Running);
    }

    [Fact]
    public async Task A_start_that_fails_unexpectedly_gives_its_container_back()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.CreateAnswer = "not json";

        await Assert.ThrowsAsync<JsonException>(() => sandbox.InvokeAsync(Cancel));

        Assert.Equal((0, 0), sandbox.Pool.Counts());
        Assert.Empty(sandbox.Docker.Running);
    }

    [Fact]
    public async Task A_site_start_that_fails_unexpectedly_gives_its_container_back_and_answers_start_failed()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.CreateAnswer = "not json";

        var refused = await Assert.ThrowsAsync<SandboxProblemException>(() => sandbox.SiteAsync(Cancel));

        Assert.Equal(SandboxErrors.StartFailed, refused.Error);
        Assert.Equal((0, 0), sandbox.Pool.Counts());
        Assert.Empty(sandbox.Docker.Running);
    }

    [Fact]
    public async Task A_call_that_answers_keeps_its_container_warm()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());

        var first = await sandbox.InvokeAsync(Cancel);
        var second = await sandbox.InvokeAsync(Cancel);

        Assert.Equal(SandboxOutcome.Ok, first.Outcome);
        Assert.True(first.ColdStart);
        Assert.False(second.ColdStart);
        Assert.Equal(first.SandboxId, second.SandboxId);
        Assert.Equal((1, 0), sandbox.Pool.Counts());
        Assert.Single(sandbox.Docker.Running);
    }
}
