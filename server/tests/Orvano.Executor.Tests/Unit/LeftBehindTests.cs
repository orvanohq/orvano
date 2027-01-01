using System.Net;
using System.Text;
using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// What a Docker that fails once leaves behind is found again (spec 0053, AC-3, AC-5 and AC-11): containers, networks and
/// images go in the end, and a container that still runs is never taken for one that ended.
/// </summary>
public sealed class LeftBehindTests
{
    private const string Project = FakeSandbox.Project;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_container_whose_removal_failed_keeps_its_address_until_the_reaper_removes_it()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        await sandbox.InvokeAsync(Cancel);
        var container = Assert.Single(sandbox.Pool.TakeAll(_ => true));

        sandbox.Docker.Intercept = Fail("DELETE /containers/");
        await sandbox.Containers.RemoveAsync(container, "purged");
        await sandbox.ReapAsync(Cancel);
        Assert.Single(sandbox.Docker.Running);
        var (_, other) = await sandbox.Networks.LeaseAsync(Project, SandboxKind.Run, "other", Cancel);
        Assert.NotEqual(container.Lease!.Address, other.Address);

        sandbox.Docker.Intercept = null;
        await sandbox.ReapAsync(Cancel);
        Assert.Empty(sandbox.Docker.Running);
        var (_, next) = await sandbox.Networks.LeaseAsync(Project, SandboxKind.Run, "next", Cancel);
        Assert.Equal(container.Lease.Address, next.Address);
    }

    [Fact]
    public async Task A_container_docker_is_still_removing_keeps_its_address_until_it_is_gone()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        await sandbox.InvokeAsync(Cancel);
        var container = Assert.Single(sandbox.Pool.TakeAll(_ => true));

        // What Docker answers while an earlier removal, whose answer never came, still runs.
        sandbox.Docker.Intercept = (request, _) => Task.FromResult(request.StartsWith("DELETE /containers/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"message":"removal of container is already in progress"}""") }
            : null);
        await sandbox.Containers.RemoveAsync(container, "purged");
        await sandbox.ReapAsync(Cancel);
        var (_, other) = await sandbox.Networks.LeaseAsync(Project, SandboxKind.Run, "other", Cancel);
        Assert.NotEqual(container.Lease!.Address, other.Address);

        sandbox.Docker.Intercept = null;
        await sandbox.ReapAsync(Cancel);
        Assert.Empty(sandbox.Docker.Running);
        var (_, next) = await sandbox.Networks.LeaseAsync(Project, SandboxKind.Run, "next", Cancel);
        Assert.Equal(container.Lease.Address, next.Address);
    }

    [Fact]
    public async Task A_build_takes_the_place_of_its_own_container_whose_removal_failed()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.Intercept = async (request, ct) =>
        {
            await EndBuild(sandbox, request, exitCode: 1);
            return await Fail("DELETE /containers/")(request, ct);
        };
        Assert.Contains("\"exit_code\"", await BuildAsync(sandbox), StringComparison.Ordinal);
        Assert.Single(sandbox.Docker.Running);

        sandbox.Docker.Intercept = (request, _) => EndBuild(sandbox, request, exitCode: 0);
        Assert.Contains("\"succeeded\"", await BuildAsync(sandbox), StringComparison.Ordinal);
        Assert.Empty(sandbox.Docker.Running);
    }

    [Fact]
    public async Task A_build_whose_old_container_still_cannot_be_removed_starts_nothing()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.Intercept = async (request, ct) =>
        {
            await EndBuild(sandbox, request, exitCode: 1);
            return await Fail("DELETE /containers/")(request, ct);
        };
        await BuildAsync(sandbox);

        var refused = await Assert.ThrowsAsync<SandboxProblemException>(() => BuildAsync(sandbox));

        Assert.Equal(SandboxErrors.DockerUnavailable, refused.Error);
    }

    [Fact]
    public async Task A_container_docker_cannot_speak_for_is_followed_again_not_taken_for_ended()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        var follows = 0;
        var inspects = 0;
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sandbox.Docker.Intercept = (request, _) =>
        {
            if (request.EndsWith("/logs", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref follows) == 1)
                {
                    // The follow breaks off at once.
                    return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
                }

                again.TrySetResult();
            }

            return Task.FromResult(follows == 1 && IsInspect(request) && Interlocked.Increment(ref inspects) <= 2 ? FakeSandbox.DockerNames.Failed() : null);
        };

        await sandbox.SiteAsync(Cancel);
        await again.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);

        Assert.Equal((1, 0), sandbox.Pool.Counts());
        Assert.Single(sandbox.Docker.Running);
    }

    [Fact]
    public async Task A_project_whose_network_could_not_be_removed_gets_a_network_the_executor_is_on()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        await sandbox.InvokeAsync(Cancel);
        Assert.Single(sandbox.Docker.Joined);
        sandbox.Docker.Intercept = Fail("DELETE /networks/");
        await Assert.ThrowsAsync<DockerException>(() => sandbox.Purges.ForgetProjectAsync(Project, Cancel));
        Assert.Empty(sandbox.Docker.Joined);
        sandbox.Docker.Intercept = null;

        var result = await sandbox.InvokeAsync(Cancel);

        Assert.Equal(SandboxOutcome.Ok, result.Outcome);
        Assert.Equal(Assert.Single(sandbox.Docker.Networks), Assert.Single(sandbox.Docker.Joined).Key);
    }

    [Theory]
    [InlineData("POST /containers/create")]
    [InlineData("POST /containers/orvano-sb-unit-b-bld_1/start")]
    [InlineData("POST /commit")]
    public async Task A_build_running_when_its_project_is_purged_leaves_no_image(string at)
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        var purged = false;
        sandbox.Docker.Intercept = async (request, ct) =>
        {
            if (request == at && !purged)
            {
                purged = true;
                await sandbox.Purges.ForgetProjectAsync(Project, ct);
            }

            return await EndBuild(sandbox, request, exitCode: 0);
        };

        var lines = await BuildAsync(sandbox);

        Assert.True(purged);
        Assert.Empty(sandbox.Docker.Images);
        Assert.Empty(sandbox.Docker.Running);
        Assert.Contains("\"cancelled\"", lines, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_build_whose_caller_leaves_while_it_is_committed_leaves_no_image()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        sandbox.Docker.Intercept = async (request, _) =>
        {
            if (request == "POST /commit")
            {
                await caller.CancelAsync();
            }

            return await EndBuild(sandbox, request, exitCode: 0);
        };

        await sandbox.BuildAsync(new MemoryStream(), caller.Token);

        Assert.Empty(sandbox.Docker.Images);
        Assert.Empty(sandbox.Docker.Running);
    }

    private static async Task<string> BuildAsync(FakeSandbox sandbox)
    {
        var output = new MemoryStream();
        await sandbox.BuildAsync(output, Cancel);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>Lets the build's command end as soon as the executor waits for it.</summary>
    private static Task<HttpResponseMessage?> EndBuild(FakeSandbox sandbox, string request, long exitCode)
    {
        if (request.EndsWith("/wait", StringComparison.Ordinal))
        {
            sandbox.Docker.Exit(request.Split('/')[2], exitCode);
        }

        return Task.FromResult<HttpResponseMessage?>(null);
    }

    private static Func<string, CancellationToken, Task<HttpResponseMessage?>> Fail(string start) =>
        (request, _) => Task.FromResult(request.StartsWith(start, StringComparison.Ordinal) ? FakeSandbox.DockerNames.Failed() : null);

    private static bool IsInspect(string request) =>
        request.StartsWith("GET /containers/", StringComparison.Ordinal) && request.EndsWith("/json", StringComparison.Ordinal) && request != "GET /containers/json";
}
