using System.Text;
using System.Text.Json;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Support;

/// <summary>Shorthands the Docker suites share: an invocation of the probe, its JSON answer, and the problem code a call fails with.</summary>
internal static class Calls
{
    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static SandboxInvocationRequest Invocation(this SandboxEnvironment sandbox, string pathAndQuery, string? body = null,
        string? projectId = null, string? imageId = null, SandboxLimits? limits = null, IReadOnlyDictionary<string, string>? env = null,
        string key = "probe", IReadOnlyDictionary<string, string>? headers = null)
    {
        var parts = pathAndQuery.Split('?', 2);
        return new SandboxInvocationRequest(
            projectId ?? sandbox.ProbeProjectId,
            imageId ?? sandbox.ProbeImageId,
            key,
            limits ?? new SandboxLimits(256, 0.5, 15000, 4),
            env,
            new SandboxHttpRequest(body is null ? "GET" : "POST", parts[0], parts.Length > 1 ? parts[1] : null, headers,
                body is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(body))));
    }

    /// <summary>Invokes the probe with a fresh warm key, so no other test's container answers.</summary>
    public static Task<SandboxInvocationResult> ProbeAsync(this SandboxEnvironment sandbox, string pathAndQuery, string? body = null,
        SandboxLimits? limits = null, IReadOnlyDictionary<string, string>? env = null, string? key = null) =>
        sandbox.Client().InvokeAsync(sandbox.Invocation(pathAndQuery, body, limits: limits, env: env, key: key ?? NewKey()), Cancel);

    /// <summary>Invokes the probe and answers its JSON body, failing unless the outcome is ok.</summary>
    public static async Task<JsonElement> AskAsync(this SandboxEnvironment sandbox, string pathAndQuery, string? body = null, string? key = null) =>
        Body(await sandbox.ProbeAsync(pathAndQuery, body, key: key));

    public static string NewKey() => "k-" + Guid.NewGuid().ToString("N")[..12];

    public static JsonElement Body(SandboxInvocationResult result)
    {
        Assert.True(result.Outcome == SandboxOutcome.Ok, $"Outcome {result.Outcome}");
        using var document = JsonDocument.Parse(Convert.FromBase64String(result.BodyBase64 ?? ""));
        return document.RootElement.Clone();
    }

    /// <summary>The problem code a call fails with.</summary>
    public static async Task<string> ProblemAsync(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<ExecutorProblemException>(call);
        return e.Problem.Code;
    }
}
