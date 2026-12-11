using System.Net;
using System.Text;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>Runs and warm reuse thickened (spec 0053, AC-6 and AC-2): every outcome, the input rules over HTTP, admission and the image checks.</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class RunTests(SandboxEnvironment sandbox)
{
    [Fact]
    public async Task The_control_api_refuses_a_missing_or_wrong_token()
    {
        using var raw = sandbox.RawClient();
        using var none = await raw.GetAsync("/v1/sandbox/status", Cancel);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/sandbox/status");
        request.Headers.Authorization = new("Bearer", sandbox.Token + "x");
        using var wrong = await raw.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("sandbox.unauthorized", await wrong.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_function_answer_of_any_status_is_ok_and_passed_through()
    {
        var result = await sandbox.ProbeAsync("/no-such-route");

        Assert.Equal(SandboxOutcome.Ok, result.Outcome);
        Assert.Equal(404, result.Status);
        Assert.Equal("application/json", result.Headers!.Single(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public async Task The_request_reaches_the_function_with_host_sandbox_and_without_hop_by_hop_headers()
    {
        var headers = new Dictionary<string, string>
        {
            ["Connection"] = "X-Drop",
            ["X-Drop"] = "1",
            ["Keep-Alive"] = "timeout=5",
            ["Proxy-Authorization"] = "Basic x",
            ["X-Keep"] = "kept",
        };
        var result = await sandbox.Client().InvokeAsync(sandbox.Invocation("/echo?a=1&b=two", "payload", key: NewKey(), headers: headers), Cancel);

        var echo = Body(result);
        var seen = echo.GetProperty("headers");
        Assert.Equal("POST", echo.GetProperty("method").GetString());
        Assert.Equal("/echo?a=1&b=two", echo.GetProperty("url").GetString());
        Assert.Equal("payload", echo.GetProperty("body").GetString());
        Assert.Equal("sandbox", seen.GetProperty("host").GetString());
        Assert.Equal("kept", seen.GetProperty("x-keep").GetString());
        Assert.False(seen.TryGetProperty("x-drop", out _));
        Assert.False(seen.TryGetProperty("keep-alive", out _));
        Assert.False(seen.TryGetProperty("proxy-authorization", out _));
    }

    [Fact]
    public async Task The_function_sees_its_env_beside_the_fixed_variables()
    {
        var env = Body(await sandbox.ProbeAsync("/env", env: new Dictionary<string, string> { ["GREETING"] = "hi" }));

        Assert.Equal("hi", env.GetProperty("GREETING").GetString());
        Assert.Equal("8080", env.GetProperty("PORT").GetString());
        Assert.Equal("1", env.GetProperty("ORVANO_SANDBOX").GetString());
        Assert.StartsWith("http://10.214.", env.GetProperty("HTTPS_PROXY").GetString(), StringComparison.Ordinal);
        Assert.Equal("", env.GetProperty("NO_PROXY").GetString());
    }

    [Fact]
    public async Task A_different_env_is_a_different_warm_container()
    {
        var key = NewKey();
        var one = await sandbox.ProbeAsync("/", env: new Dictionary<string, string> { ["V"] = "1" }, key: key);
        var two = await sandbox.ProbeAsync("/", env: new Dictionary<string, string> { ["V"] = "2" }, key: key);

        Assert.NotEqual(one.SandboxId, two.SandboxId);
        Assert.True(two.ColdStart);
    }

    [Fact]
    public async Task A_crash_removes_the_container_and_the_next_call_starts_cold()
    {
        var key = NewKey();
        var crash = await sandbox.ProbeAsync("/crash", key: key);
        var next = await sandbox.ProbeAsync("/", key: key);

        Assert.Equal(SandboxOutcome.Crashed, crash.Outcome);
        Assert.True(next.ColdStart);
        Assert.NotEqual(crash.SandboxId, next.SandboxId);
        Assert.False(await ContainerExistsAsync(crash.SandboxId));
    }

    [Fact]
    public async Task A_call_past_its_timeout_ends_with_timeout_and_is_never_reused()
    {
        var key = NewKey();
        var limits = new SandboxLimits(256, 0.5, 1000, 4);
        var slow = await sandbox.ProbeAsync("/sleep?ms=5000", limits: limits, key: key);
        var next = await sandbox.ProbeAsync("/", limits: limits, key: key);

        Assert.Equal(SandboxOutcome.Timeout, slow.Outcome);
        Assert.InRange(slow.DurationMs, 1000, 9000);
        Assert.True(next.ColdStart);
        Assert.False(await ContainerExistsAsync(slow.SandboxId));
    }

    [Fact]
    public async Task Allocating_past_the_memory_limit_ends_with_out_of_memory()
    {
        var result = await sandbox.ProbeAsync("/alloc?mb=512", limits: new SandboxLimits(128, 0.5, 30000, 4));

        Assert.Equal(SandboxOutcome.OutOfMemory, result.Outcome);
        Assert.False(await ContainerExistsAsync(result.SandboxId));
    }

    [Fact]
    public async Task An_answer_over_the_body_cap_is_response_too_large()
    {
        var result = await sandbox.ProbeAsync($"/big?bytes={(6 * 1024 * 1024) + 1}");

        Assert.Equal(SandboxOutcome.ResponseTooLarge, result.Outcome);
        Assert.Null(result.BodyBase64);
    }

    [Fact]
    public async Task An_answer_just_under_the_cap_comes_back_whole()
    {
        var result = await sandbox.ProbeAsync($"/big?bytes={6 * 1024 * 1024}");

        Assert.Equal(SandboxOutcome.Ok, result.Outcome);
        Assert.Equal(6 * 1024 * 1024, Convert.FromBase64String(result.BodyBase64!).Length);
    }

    [Fact]
    public async Task A_function_that_exits_at_start_or_never_gets_ready_is_start_failed()
    {
        var project = Orvano.Wire.Ids.ProjectId.New().ToString();
        try
        {
            var exits = await BuildAsync(project, "exits", ["sh", "-c", "exit 1"]);
            var never = await BuildAsync(project, "never", ["sleep", "600"]);

            var first = await sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: exits, key: NewKey()), Cancel);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var second = await sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: never, key: NewKey()), Cancel);

            Assert.Equal(SandboxOutcome.StartFailed, first.Outcome);
            Assert.Equal(SandboxOutcome.StartFailed, second.Outcome);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(30));
            Assert.False(await ContainerExistsAsync(second.SandboxId));
        }
        finally
        {
            await sandbox.Client().ForgetProjectAsync(project, Cancel);
        }
    }

    [Fact]
    public async Task A_second_call_past_the_warm_key_concurrency_is_busy()
    {
        var key = NewKey();
        var limits = new SandboxLimits(128, 0.5, 15000, 1);
        var slow = sandbox.ProbeAsync("/sleep?ms=4000", limits: limits, key: key);
        await Task.Delay(1500, Cancel);

        Assert.Equal("sandbox.busy", await ProblemAsync(() => sandbox.ProbeAsync("/", limits: limits, key: key)));
        Assert.Equal(SandboxOutcome.Ok, (await slow).Outcome);
    }

    public static TheoryData<string, string> BadBodies => new()
    {
        { """{"project_id":"prj_x","image_id":"sha256:00","key":"k","limits":{"memory_mb":128,"cpus":1,"timeout_ms":5000,"concurrency":1},"request":{"method":"GET","path":"/"}}""", "sandbox.invalid_request" },
        { "not json", "sandbox.invalid_request" },
        { """{"project_id":"PROJECT","image_id":"IMAGE","key":"k","limits":{"memory_mb":32,"cpus":1,"timeout_ms":5000,"concurrency":1},"request":{"method":"GET","path":"/"}}""", "sandbox.limit_out_of_range" },
        { """{"project_id":"PROJECT","image_id":"IMAGE","key":"k","limits":{"memory_mb":128,"cpus":1,"timeout_ms":5000,"concurrency":1},"env":{"HTTPS_PROXY":""},"request":{"method":"GET","path":"/"}}""", "sandbox.invalid_request" },
        { """{"project_id":"PROJECT","image_id":"IMAGE","key":"k","limits":{"memory_mb":128,"cpus":1,"timeout_ms":5000,"concurrency":1},"request":{"method":"GET","path":"/","body_base64":"%"}}""", "sandbox.invalid_request" },
    };

    [Theory]
    [MemberData(nameof(BadBodies))]
    public async Task A_bad_invocation_body_answers_its_problem_and_starts_nothing(string body, string code)
    {
        var before = await sandbox.Client().GetStatusAsync(Cancel);
        using var raw = sandbox.RawClient();
        raw.DefaultRequestHeaders.Authorization = new("Bearer", sandbox.Token);
        using var content = new StringContent(body.Replace("PROJECT", sandbox.ProbeProjectId).Replace("IMAGE", sandbox.ProbeImageId), Encoding.UTF8, "application/json");

        using var response = await raw.PostAsync("/v1/sandbox/invocations", content, Cancel);

        Assert.Contains(code, await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        var after = await sandbox.Client().GetStatusAsync(Cancel);
        Assert.Equal(before.WarmContainers + before.BusyContainers, after.WarmContainers + after.BusyContainers);
    }

    [Fact]
    public async Task A_body_over_the_cap_answers_413()
    {
        var request = sandbox.Invocation("/echo", new string('x', (6 * 1024 * 1024) + 10), key: NewKey());

        Assert.Equal("sandbox.body_too_large", await ProblemAsync(() => sandbox.Client().InvokeAsync(request, Cancel)));
    }

    [Fact]
    public async Task Another_project_image_and_a_base_image_both_answer_image_not_found()
    {
        var other = Orvano.Wire.Ids.ProjectId.New().ToString();
        var baseImage = (await DockerCli.OutputAsync("image", "inspect", "-f", "{{.Id}}", SandboxEnvironment.BaseImage)).Trim();
        var missing = "sha256:" + new string('0', 64);

        Assert.Equal("sandbox.image_not_found", await ProblemAsync(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: other, key: NewKey()), Cancel)));
        Assert.Equal("sandbox.image_not_found", await ProblemAsync(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/", imageId: baseImage, key: NewKey()), Cancel)));
        Assert.Equal("sandbox.image_not_found", await ProblemAsync(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/", imageId: missing, key: NewKey()), Cancel)));
    }

    [Fact]
    public async Task Deleting_an_image_removes_its_warm_container_first()
    {
        var project = Orvano.Wire.Ids.ProjectId.New().ToString();
        var image = await sandbox.BuildProbeAsync(project, "deleteme");
        var warm = await sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: image, key: NewKey()), Cancel);
        Assert.True(await ContainerExistsAsync(warm.SandboxId));

        await sandbox.Client().DeleteImageAsync(project, "deleteme", Cancel);
        await sandbox.Client().DeleteImageAsync(project, "deleteme", Cancel);

        Assert.False(await ContainerExistsAsync(warm.SandboxId));
        Assert.Equal("sandbox.image_not_found", await ProblemAsync(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: project, imageId: image, key: NewKey()), Cancel)));
        await sandbox.Client().ForgetProjectAsync(project, Cancel);
    }

    [Fact]
    public async Task When_orvano_hangs_up_the_container_is_killed_and_removed()
    {
        var key = NewKey();
        using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        hangUp.CancelAfter(TimeSpan.FromSeconds(3));
        var before = await RunContainersAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sandbox.Client().InvokeAsync(sandbox.Invocation("/sleep?ms=60000", key: key), hangUp.Token));

        var started = (await RunContainersAsync()).Except(before).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (started.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, Cancel);
            started = (await RunContainersAsync()).Intersect(started).ToList();
        }

        Assert.Empty(started);
        Assert.True((await sandbox.ProbeAsync("/", key: key)).ColdStart);
    }

    private async Task<string> BuildAsync(string project, string buildId, string[] start)
    {
        using var source = SandboxEnvironment.ProbeSource();
        var result = await sandbox.Client().BuildAsync(
            new SandboxBuildRequest(project, buildId, SandboxEnvironment.BaseImage, ["true"], start, null), source, null, Cancel);
        return result.ImageId ?? throw new InvalidOperationException($"build {buildId} failed: {result.Reason}");
    }

    internal static async Task<bool> ContainerExistsAsync(string sandboxId) =>
        (await DockerCli.ListAsync("container", $"name=orvano-sb-{SandboxEnvironment.Instance}-{sandboxId}")).Count > 0;

    private static async Task<IReadOnlyList<string>> RunContainersAsync() =>
        await DockerCli.ListAsync("container", "label=orvano.sandbox=run", $"label=orvano.instance={SandboxEnvironment.Instance}");
}
