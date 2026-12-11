using System.Text;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests;

/// <summary>
/// The tracer bullet (spec 0053, Critical test scenarios, happy path): the probe built from a tar on the allowed base
/// image with its logs streamed, run twice with one cold start and one warm reuse in the same container, and one allowed
/// egress call made from it.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class TracerBulletTests(SandboxEnvironment sandbox)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_status_is_ready()
    {
        var status = await sandbox.Client().GetStatusAsync(Cancel);

        Assert.True(status.Docker.Reachable);
        Assert.True(status.Docker.Supported);
        Assert.False(string.IsNullOrEmpty(status.Docker.ApiVersion));
        Assert.Equal(sandbox.Runtime, status.Runtime.Name);
        Assert.True(status.Runtime.Available);
    }

    [Fact]
    public async Task A_build_streams_its_logs_then_one_result_with_the_image()
    {
        var projectId = Orvano.Wire.Ids.ProjectId.New().ToString();
        var lines = new List<SandboxBuildLine>();
        using var source = SandboxEnvironment.ProbeSource();

        var result = await sandbox.Client().BuildAsync(
            new SandboxBuildRequest(projectId, "tracer", SandboxEnvironment.BaseImage, ["sh", "-c", "echo hello from the build && ls /workspace"],
                ["node", "/workspace/server.js"], null),
            source, line => { lines.Add(line); return Task.CompletedTask; }, Cancel);

        Assert.Equal("succeeded", result.Status);
        Assert.StartsWith("sha256:", result.ImageId, StringComparison.Ordinal);
        Assert.Contains(lines, l => l is { Type: "log", Stream: "stdout", Line: "hello from the build" });
        Assert.Contains(lines, l => l is { Type: "log", Line: "server.js" });
        await sandbox.Client().ForgetProjectAsync(projectId, Cancel);
    }

    [Fact]
    public async Task A_run_starts_cold_then_reuses_the_warm_container()
    {
        var client = sandbox.Client();

        var key = "cold-then-warm";
        var first = await client.InvokeAsync(Invocation("/echo", "hello", key: key), Cancel);
        var second = await client.InvokeAsync(Invocation("/echo", "again", key: key), Cancel);

        Assert.Equal(SandboxOutcome.Ok, first.Outcome);
        Assert.Equal(200, first.Status);
        Assert.Equal("hello", Body(first).GetProperty("body").GetString());
        Assert.Equal(SandboxOutcome.Ok, second.Outcome);
        Assert.Equal("again", Body(second).GetProperty("body").GetString());
        Assert.True(first.ColdStart);
        Assert.False(second.ColdStart);
        Assert.Equal(first.SandboxId, second.SandboxId);
        Assert.Matches("^r-[a-f0-9]{12}$", first.SandboxId);
    }

    [Fact]
    public async Task A_run_reaches_an_allowed_host_through_the_egress_proxy()
    {
        var hits = sandbox.ListenerHits;
        var target = $"{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}";

        var result = await sandbox.Client().InvokeAsync(Invocation($"/connect?target={Uri.EscapeDataString(target)}"), Cancel);

        var answer = Body(result);
        Assert.Equal(200, answer.GetProperty("status").GetInt32());
        Assert.Equal("egress-ok", answer.GetProperty("body").GetString());
        Assert.True(sandbox.ListenerHits > hits);
    }

    internal SandboxInvocationRequest Invocation(string pathAndQuery, string? body = null, string? projectId = null, string? imageId = null,
        SandboxLimits? limits = null, IReadOnlyDictionary<string, string>? env = null, string key = "probe")
    {
        var parts = pathAndQuery.Split('?', 2);
        return new SandboxInvocationRequest(
            projectId ?? sandbox.ProbeProjectId,
            imageId ?? sandbox.ProbeImageId,
            key,
            limits ?? new SandboxLimits(256, 0.5, 15000, 4),
            env,
            new SandboxHttpRequest(body is null ? "GET" : "POST", parts[0], parts.Length > 1 ? parts[1] : null, null,
                body is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(body))));
    }

    internal static JsonElement Body(SandboxInvocationResult result)
    {
        Assert.True(result.Outcome == SandboxOutcome.Ok, $"Outcome {result.Outcome}");
        using var document = JsonDocument.Parse(Convert.FromBase64String(result.BodyBase64 ?? ""));
        return document.RootElement.Clone();
    }
}
