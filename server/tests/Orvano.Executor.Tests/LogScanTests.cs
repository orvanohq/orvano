using Orvano.Executor.Tests.Support;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>What the executor logs (spec 0053, AC-14): names, outcomes and reasons, never an env value, the token, a body, a header value or a build log line.</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class LogScanTests(SandboxEnvironment sandbox)
{
    [Fact]
    public async Task No_secret_env_value_body_header_or_build_line_reaches_the_log()
    {
        var secret = "planted-env-" + Guid.NewGuid().ToString("N");
        var body = "planted-body-" + Guid.NewGuid().ToString("N");
        var header = "planted-header-" + Guid.NewGuid().ToString("N");
        var buildLine = "planted-build-line-" + Guid.NewGuid().ToString("N");

        var request = sandbox.Invocation("/echo", body, env: new Dictionary<string, string> { ["API_SECRET"] = secret }, key: NewKey(),
            headers: new Dictionary<string, string> { ["X-Planted"] = header });
        await sandbox.Client().InvokeAsync(request, Cancel);
        await sandbox.ProbeAsync($"/crash?{body}", env: new Dictionary<string, string> { ["API_SECRET"] = secret });
        await sandbox.ProbeAsync($"/connect?target={Uri.EscapeDataString("example.com:443")}&path=/{body}");
        var project = Orvano.Wire.Ids.ProjectId.New().ToString();
        using (var source = SandboxEnvironment.ProbeSource())
        {
            await sandbox.Client().BuildAsync(new Orvano.Wire.Sandbox.SandboxBuildRequest(project, "loud", SandboxEnvironment.BaseImage,
                ["sh", "-c", $"echo {buildLine}; echo {buildLine} >&2; exit 3"], ["true"], null), source, null, Cancel);
        }

        await sandbox.Client().ForgetProjectAsync(project, Cancel);
        var log = await sandbox.ExecutorLogsAsync();

        Assert.Contains(sandbox.ProbeProjectId, log, StringComparison.Ordinal);
        Assert.Contains("host_not_allowed", log, StringComparison.Ordinal);
        foreach (var planted in new[] { secret, body, header, buildLine, sandbox.Token })
        {
            Assert.DoesNotContain(planted, log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Every_log_line_is_json()
    {
        var log = await sandbox.ExecutorLogsAsync();

        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = System.Text.Json.JsonDocument.Parse(line);
        }
    }
}
