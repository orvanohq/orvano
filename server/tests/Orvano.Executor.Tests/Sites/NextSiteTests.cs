using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests.Sites;

/// <summary>
/// A Next.js app on the executor (spec 0082, AC-4, AC-9, AC-10 and AC-12): the fixture in <c>Sites/NextApp</c> builds in
/// the Node 22 runtime image with <c>build-nextjs</c>, runs from its standalone output with <c>start-nextjs</c>, and
/// answers server rendered pages, route handlers, public files and a streamed page through <c>/v1/sandbox/site_requests</c>,
/// several requests sharing one instance; a blocked event loop is found by the probe, and the instance's output and
/// lifecycle reach the drain.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class NextSiteTests(SandboxEnvironment sandbox)
{
    private const string Registry = "orvano-test";

    private const string Pool = "10.217.0.0/16";

    private static readonly SandboxBuildLimits BuildLimits = new(2048, 2, 600_000);

    [Fact]
    public async Task A_next_app_builds_and_serves_pages_routes_files_and_streams_from_shared_instances()
    {
        var runtime = FunctionRuntimes.Find("node22")!;
        var baseImage = runtime.Reference(Registry, FunctionRuntimes.ReleaseVersion);
        await FunctionRuntimeImages.EnsureAsync(runtime.Id, baseImage);
        await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        await using var executor = await sandbox.StartExtraExecutorAsync(SandboxEnvironment.ExtraInstance, Pool, new Dictionary<string, string>
        {
            ["Executor__Builds__BaseImages"] = "",
            ["Executor__Builds__RuntimeRegistry"] = Registry,

            // The real registry: npm ci fetches Next.js and React through the build proxy.
            ["Executor__Egress__BuildHosts"] = "registry.npmjs.org",
        });
        var client = sandbox.ClientFor(executor);
        var project = ProjectId.New().ToString();
        var key = SiteDeploymentId.New() + ":production";
        try
        {
            var image = await BuildAsync(client, project, baseImage);
            SandboxSiteRequest Request(string path, string? query = null, string method = "GET", int timeoutMs = 30_000,
                IReadOnlyList<SandboxHeader>? headers = null, IReadOnlyDictionary<string, string>? env = null) =>
                new(project, image, key, new SandboxSiteLimits(512, 1, timeoutMs, 60_000, 2, 8, 10 * 1024 * 1024),
                    env ?? new Dictionary<string, string> { ["ORVANO_SITE"] = "fixture", ["GREETING"] = "hi" },
                    new SandboxSiteHttp(method, path, query, "shop.sites.test", headers ?? []));

            // A server rendered page, on a new instance.
            var page = await SendAsync(client, Request("/"));
            Assert.Equal(200, page.Head.Status);
            Assert.True(page.Head.ColdStart);
            Assert.Contains("""<p id="site">fixture</p>""", page.Text, StringComparison.Ordinal);
            Assert.Contains(page.Head.Headers, h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && h.Value.StartsWith("text/html", StringComparison.Ordinal));

            // A route handler on the same warm instance: Host from the spec, the forwarded headers and cookie as sent.
            var hello = await SendAsync(client, Request("/api/hello", "q=1", headers:
            [
                new("X-Forwarded-Proto", "https"), new("X-Forwarded-For", "203.0.113.9"), new("X-Forwarded-Host", "shop.sites.test"),
                new("Cookie", "theme=dark"),
            ]));
            Assert.Equal(200, hello.Head.Status);
            Assert.False(hello.Head.ColdStart);
            Assert.Equal(page.Head.SandboxId, hello.Head.SandboxId);
            var json = JsonDocument.Parse(hello.Text).RootElement;
            Assert.Equal("shop.sites.test", json.GetProperty("host").GetString());
            Assert.Equal("https", json.GetProperty("forwardedProto").GetString());
            Assert.Equal("theme=dark", json.GetProperty("cookie").GetString());
            Assert.Equal("1", json.GetProperty("query").GetString());

            // A request body streams through.
            var bytes = new byte[300 * 1024];
            await using (var post = await client.SiteRequestAsync(Request("/api/hello", method: "POST",
                headers: [new("Content-Type", "application/octet-stream")]), new MemoryStream(bytes), bytes.Length, Cancel))
            {
                var received = JsonDocument.Parse(await new StreamReader(post.Body).ReadToEndAsync(Cancel)).RootElement;
                Assert.Equal(bytes.Length, received.GetProperty("received").GetInt32());
            }

            // public/ and .next/static are served by the standalone server.
            Assert.Equal("a static file from public", (await SendAsync(client, Request("/hello.txt"))).Text.Trim());
            var chunk = System.Text.RegularExpressions.Regex.Match(page.Text, "/_next/static/[^\"]+\\.js").Value;
            Assert.Equal(200, (await SendAsync(client, Request(chunk))).Head.Status);

            // The env reaches the app; the executor never sends a value back in its own answers.
            var env = JsonDocument.Parse((await SendAsync(client, Request("/api/env", "name=GREETING&expect=hi"))).Text).RootElement;
            Assert.True(env.GetProperty("equals").GetBoolean());

            // A streamed page: the head and the first part arrive before the late part is ready.
            var watch = Stopwatch.StartNew();
            await using (var streamed = await client.SiteRequestAsync(Request("/stream"), null, null, Cancel))
            {
                var buffer = new byte[4096];
                var first = await streamed.Body.ReadAsync(buffer, Cancel);
                var firstAt = watch.ElapsedMilliseconds;
                var rest = Encoding.UTF8.GetString(buffer, 0, first) + await new StreamReader(streamed.Body).ReadToEndAsync(Cancel);
                Assert.True(firstAt < 1200, $"the first bytes came after {firstAt} ms");
                Assert.True(watch.ElapsedMilliseconds >= 1400, "the late part came too soon");
                Assert.Contains("late part", rest, StringComparison.Ordinal);
            }

            // Requests in flight together share an instance up to requests_per_instance.
            var slow = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync(client, Request("/api/slow", "ms=800"))));
            Assert.Single(slow.Select(s => s.Head.SandboxId).Distinct());

            // A reserved name is refused before anything runs.
            var refused = await Assert.ThrowsAsync<ExecutorProblemException>(() =>
                client.SiteRequestAsync(Request("/", env: new Dictionary<string, string> { ["NODE_OPTIONS"] = "--require /tmp/x.js" }), null, null, Cancel));
            Assert.Equal("sandbox.invalid_request", refused.Problem.Code);

            // A blocked event loop: the head times out, the probe finds the instance unresponsive and it goes.
            var spun = await Assert.ThrowsAsync<ExecutorProblemException>(() => client.SiteRequestAsync(Request("/api/spin", timeoutMs: 2000), null, null, Cancel));
            Assert.Equal("sandbox.timeout", spun.Problem.Code);
            var after = await SendAsync(client, Request("/"));
            Assert.True(after.Head.ColdStart);
            Assert.NotEqual(page.Head.SandboxId, after.Head.SandboxId);

            // The instance's output and lifecycle reach the drain, for this project only.
            var lines = new List<SandboxSiteLogLine>();
            for (var i = 0; i < 20 && !lines.Any(l => l.Stream == "stopped"); i++)
            {
                lines.AddRange((await client.DrainSiteLogsAsync(Cancel)).Lines.Where(l => l.ProjectId == project));
                await Task.Delay(250, Cancel);
            }

            Assert.Contains(lines, l => l.Stream == "started" && l.SandboxId == page.Head.SandboxId && l.Key == key);
            Assert.Contains(lines, l => l.Stream == "stopped" && l.SandboxId == page.Head.SandboxId && l.Reason == "unresponsive");
            Assert.Contains(lines, l => l.Stream == "stdout" && l.Line.Contains("Ready in", StringComparison.Ordinal));
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    private static async Task<string> BuildAsync(ExecutorClient client, string project, string baseImage)
    {
        var lines = new List<string>();
        var result = await client.BuildAsync(
            new SandboxBuildRequest(project, "next", baseImage, ["/opt/orvano/bin/build-nextjs"], ["/opt/orvano/bin/start-nextjs"], BuildLimits),
            FunctionRuntimeTests.Folder(SandboxEnvironment.RepoRoot, "server", "tests", "Orvano.Executor.Tests", "Sites", "NextApp"),
            onStarted: null,
            onLog: line =>
            {
                lines.Add($"{line.Stream}: {line.Line}");
                return Task.CompletedTask;
            },
            Cancel);
        Assert.True(result is { Status: "succeeded", ImageId: not null }, $"next build: {result.Reason} {result.ExitCode}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");
        Assert.Contains(lines, l => l.Contains("orvano: build done", StringComparison.Ordinal));
        return result.ImageId!;
    }

    private static async Task<(SandboxSiteHead Head, string Text)> SendAsync(ExecutorClient client, SandboxSiteRequest request)
    {
        await using var answer = await client.SiteRequestAsync(request, null, null, Cancel);
        return (answer.Head, await new StreamReader(answer.Body).ReadToEndAsync(Cancel));
    }
}
