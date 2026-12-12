using System.Formats.Tar;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// The three runtime images (spec 0055, AC-2, AC-3, AC-4 and AC-12): each builds its starter template and answers it,
/// reports its pinned upstream version, sends outbound HTTP through the egress proxy from every HTTP stack it has, and
/// answers a throwing handler with <c>500</c> <c>function_failed</c>. The images are built from this checkout with the
/// test registry, once, and kept like the other base images.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class FunctionRuntimeTests(SandboxEnvironment sandbox)
{
    private const string Registry = "orvano-test";

    private const string Pool = "10.217.0.0/16";

    private static readonly SandboxBuildLimits BuildLimits = new(2048, 1, 600_000);

    public static TheoryData<string> Runtimes() => [.. FunctionRuntimes.All.Select(r => r.Id)];

    [Theory]
    [MemberData(nameof(Runtimes))]
    public async Task A_runtime_builds_its_template_and_a_check_function_that_reaches_out_through_the_proxy(string id)
    {
        var runtime = FunctionRuntimes.Find(id)!;
        var image = runtime.Reference(Registry, FunctionRuntimes.ReleaseVersion);
        await FunctionRuntimeImages.EnsureAsync(id, image);
        await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        await using var executor = await sandbox.StartExtraExecutorAsync(SandboxEnvironment.ExtraInstance, Pool, new Dictionary<string, string>
        {
            // Empty: the default, the three runtime images in the registry (AC-1).
            ["Executor__Builds__BaseImages"] = "",
            ["Executor__Builds__RuntimeRegistry"] = Registry,
        });
        var client = sandbox.ClientFor(executor);
        var project = ProjectId.New().ToString();
        try
        {
            // The starter template the CLI writes (AC-4) builds and answers.
            var template = await BuildAsync(client, project, "template", runtime, Folder(SandboxEnvironment.RepoRoot, "runtimes", id, "template"));
            var hello = await CallAsync(client, project, template, "/hello");
            Assert.Equal(200, hello.Status);
            var greeting = JsonDocument.Parse(hello.Text).RootElement;
            Assert.Equal("Hello from Orvano", greeting.GetProperty("message").GetString());
            Assert.Equal("/hello", greeting.GetProperty("path").GetString());

            var check = await BuildAsync(client, project, "check", runtime, Folder(SandboxEnvironment.RepoRoot, "server", "tests", "Orvano.Executor.Tests", "Runtimes", id));

            var version = JsonDocument.Parse((await CallAsync(client, project, check, "/version")).Text).RootElement;
            Assert.StartsWith(runtime.Version + ".", version.GetProperty("version").GetString(), StringComparison.Ordinal);

            // AC-12: every HTTP stack of the runtime finds the proxy from the environment; the sandbox has no DNS, so a
            // direct call could not even resolve the name.
            var target = Uri.EscapeDataString($"http://{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}/");
            foreach (var path in id == "node22" ? new[] { "/fetch", "/http" } : ["/fetch"])
            {
                var hits = sandbox.ListenerHits;
                var answer = JsonDocument.Parse((await CallAsync(client, project, check, $"{path}?to={target}")).Text).RootElement;
                Assert.True(answer.GetProperty("status").GetInt32() == 200, $"{id} {path}: {answer}");
                Assert.Equal("egress-ok", answer.GetProperty("body").GetString());
                Assert.True(sandbox.ListenerHits > hits, $"{id} {path} never reached the listener");
            }

            // AC-3: a throwing handler answers 500 function_failed, never its error.
            var thrown = await CallAsync(client, project, check, "/throw");
            Assert.Equal(500, thrown.Status);
            Assert.Equal("""{"error":"function_failed"}""", thrown.Text.Trim());

            // Spec 0062, AC-12: the shim marks the call on both streams, so the error it wrote is the call's own log line.
            Assert.Contains(thrown.Logs, l => l.Stream == "stderr" && l.Line.StartsWith("orvano: the handler failed", StringComparison.Ordinal));
            Assert.DoesNotContain(thrown.Logs, l => l.Line.Contains("orvano-call", StringComparison.Ordinal));
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    private static async Task<string> BuildAsync(Orvano.Modules.Functions.Executor.ExecutorClient client, string project, string buildId, FunctionRuntime runtime,
        MemoryStream source)
    {
        var lines = new List<string>();
        var started = false;
        var result = await client.BuildAsync(
            new SandboxBuildRequest(project, buildId, runtime.Reference(Registry, FunctionRuntimes.ReleaseVersion), runtime.BuildCommand, runtime.StartCommand, BuildLimits),
            source,
            onStarted: () =>
            {
                started = true;
                return Task.CompletedTask;
            },
            onLog: line =>
            {
                lines.Add($"{line.Stream}: {line.Line}");
                return Task.CompletedTask;
            },
            Cancel);
        Assert.True(started, "the executor sent no started line");
        Assert.True(result is { Status: "succeeded", ImageId: not null }, $"{runtime.Id} {buildId} build: {result.Reason} {result.ExitCode}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");
        Assert.StartsWith("sha256:", result.BaseImageId, StringComparison.Ordinal);

        // A starter's log holds the build's own steps, not the toolchain's noise about the sandbox (spec 0055, AC-3).
        Assert.DoesNotContain(lines, l => l.Contains("UNDICI-EHPA", StringComparison.Ordinal) || l.Contains("verifying workloads", StringComparison.Ordinal));
        return result.ImageId!;
    }

    private async Task<(int Status, string Text, IReadOnlyList<SandboxLogLine> Logs)> CallAsync(Orvano.Modules.Functions.Executor.ExecutorClient client, string project, string image, string pathAndQuery)
    {
        var result = await client.InvokeAsync(sandbox.Invocation(pathAndQuery, projectId: project, imageId: image, key: image[7..19],
            limits: new SandboxLimits(512, 1, 30_000, 4)), Cancel);
        Assert.True(result.Outcome == SandboxOutcome.Ok, $"{pathAndQuery}: {result.Outcome}");

        // Spec 0062, AC-12: every runtime's shim writes both end markers, so every call's logs are complete.
        Assert.True(result.LogsComplete, $"{pathAndQuery}: the call's logs are incomplete ({result.LogsDropped} dropped)");
        return (result.Status ?? 0, result.BodyBase64 is null ? "" : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(result.BodyBase64)), result.Logs ?? []);
    }

    /// <summary>A plain tar of a folder, with <c>.csproj.in</c> files named <c>.csproj</c> (they cannot sit in the repo as projects).</summary>
    private static MemoryStream Folder(params string[] parts)
    {
        var root = Path.Combine(parts);
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var name = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (name.EndsWith(".csproj.in", StringComparison.Ordinal))
                {
                    name = name[..^3];
                }

                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(File.ReadAllBytes(file)),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                });
            }
        }

        output.Position = 0;
        return output;
    }
}

/// <summary>The runtime images the Docker suites build from this checkout (spec 0055).</summary>
internal static class FunctionRuntimeImages
{
    /// <summary>Builds the runtime image from this checkout unless it exists, as <c>deploy/build-runtimes.sh</c> does.</summary>
    public static async Task EnsureAsync(string id, string image)
    {
        if ((await DockerCli.RunAsync("image", "inspect", image)).ExitCode == 0)
        {
            return;
        }

        var (exit, output, error) = await DockerCli.RunAsync("build", "--file", Path.Combine(SandboxEnvironment.RepoRoot, "deploy", $"orvano-runtime-{id}.Dockerfile"),
            "--build-arg", $"VERSION={FunctionRuntimes.ReleaseVersion}", "--tag", image, SandboxEnvironment.RepoRoot);
        Assert.True(exit == 0, $"docker build {image} failed:{Environment.NewLine}{output}{Environment.NewLine}{error}");
    }
}
