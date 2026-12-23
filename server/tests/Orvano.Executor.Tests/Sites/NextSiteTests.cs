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
/// lifecycle reach the drain. It also proves AC-13's walls on the same build: a second instance past
/// <c>requests_per_instance</c>, an out of memory kill and a fresh start, no route out of the instance to Postgres, the
/// executor, the socket proxy, another project's container or a public address, the run policy on the instance's
/// inspected configuration, no planted value in the executor's log, and scale to zero after <c>SiteIdleTimeout</c>.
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

            // The shortest idle timeout the settings allow, and a reaper that looks every two seconds, so scale to zero
            // shows within the test.
            ["Executor__Sandbox__SiteIdleTimeout"] = "00:01:00",
            ["Executor__Sandbox__ReaperInterval"] = "00:00:02",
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
                    env ?? new Dictionary<string, string> { ["ORVANO_SITE"] = "fixture", ["GREETING"] = "hi", ["PLANTED_SECRET"] = Planted.Secret },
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

            await PastRequestsPerInstanceAsync(client, Request);
            await OutOfMemoryAsync(client, Request, lines);
            await WalledInAsync(client, executor, project, Request);
            await RunPolicyAsync(Request, client);
            await NothingPlantedLoggedAsync(client, executor, Request);
            await ScaleToZeroAsync(client, project, Request, lines);
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    /// <summary>Values a request carries that must never reach the executor's own log: an env value, a header, a body.</summary>
    private static class Planted
    {
        public static readonly string Secret = "planted-site-secret-" + Guid.NewGuid().ToString("N");

        public static readonly string Header = "planted-site-header-" + Guid.NewGuid().ToString("N");

        public static readonly string Body = "planted-site-body-" + Guid.NewGuid().ToString("N");
    }

    /// <summary>AC-13: with every instance's room taken, a new request starts a second instance under the warm key.</summary>
    private static async Task PastRequestsPerInstanceAsync(ExecutorClient client, Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?,
        IReadOnlyDictionary<string, string>?, SandboxSiteRequest> request)
    {
        var slow = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SendAsync(client, request("/api/slow", "ms=2000", "GET", 30_000, null, null))));
        Assert.All(slow, s => Assert.Equal(200, s.Head.Status));
        Assert.Equal(2, slow.Select(s => s.Head.SandboxId).Distinct().Count());
    }

    /// <summary>AC-13: memory past <c>memory_mb</c> kills the instance, and the next request starts a new one.</summary>
    private static async Task OutOfMemoryAsync(ExecutorClient client, Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?,
        IReadOnlyDictionary<string, string>?, SandboxSiteRequest> request, List<SandboxSiteLogLine> lines)
    {
        string? outcome;
        try
        {
            var answer = await SendAsync(client, request("/api/memory", "mb=900", "GET", 30_000, null, null));
            outcome = $"status {answer.Head.Status}";
        }
        catch (ExecutorProblemException e)
        {
            outcome = e.Problem.Code;
        }
        catch (IOException)
        {
            outcome = "cut";
        }
        catch (HttpRequestException)
        {
            outcome = "cut";
        }

        Assert.Contains(outcome, new[] { SandboxErrors.OutOfMemory.Code, SandboxErrors.Crashed.Code, "cut" });
        var next = await SendAsync(client, request("/api/hello", null, "GET", 30_000, null, null));
        Assert.Equal(200, next.Head.Status);
        var killed = await DrainUntilAsync(client, lines, l => l.Stream == "stopped" && l.Reason is "out_of_memory" or "crashed");
        Assert.NotEqual(killed.SandboxId, next.Head.SandboxId);
    }

    /// <summary>
    /// AC-13: from inside the app, no direct connect reaches Postgres, the executors, docker-guard, the socket proxy, another project's
    /// container or a public address, and the proxy refuses a private one (fetch tunnels, so its refusal arrives as an error). Each live target is first reached by a control
    /// container outside the sandbox, so a failure is the wall and not a dead target.
    /// </summary>
    private async Task WalledInAsync(ExecutorClient client, DotNet.Testcontainers.Containers.IContainer executor, string project,
        Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?, IReadOnlyDictionary<string, string>?, SandboxSiteRequest> request)
    {
        var postgres = await SandboxEnvironment.AddressOnAsync(sandbox.Postgres, sandbox.DataNetwork);
        var proxy = await SandboxEnvironment.AddressOnAsync(sandbox.Proxy, sandbox.SocketNetwork);
        var guard = await SandboxEnvironment.AddressOnAsync(sandbox.Guard, sandbox.DockerNetwork);
        var mainExecutor = await SandboxEnvironment.AddressOnAsync(sandbox.Executor, sandbox.ExecutorNetwork);
        var thisExecutor = await SandboxEnvironment.AddressOnAsync(executor, sandbox.DockerNetwork);
        Assert.Equal(0, (await SandboxEnvironment.RunControlAsync(sandbox.DataNetwork, "sh", "-c", $"nc -z -w 3 {postgres} 5432")).ExitCode);
        Assert.Equal(0, (await SandboxEnvironment.RunControlAsync(sandbox.SocketNetwork, "sh", "-c", $"nc -z -w 3 {proxy} 2375")).ExitCode);
        Assert.Equal(0, (await SandboxEnvironment.RunControlAsync(sandbox.DockerNetwork, "sh", "-c", $"nc -z -w 3 {guard} 2375")).ExitCode);

        // Another project's container on this executor: the node22 starter, built and called once so it stays warm.
        var other = ProjectId.New().ToString();
        var neighbourImage = await BuildStarterAsync(client, other);
        var neighbour = await client.InvokeAsync(new SandboxInvocationRequest(other, neighbourImage, "neighbour", new SandboxLimits(256, 0.5, 15_000, 1), null,
            new SandboxHttpRequest("GET", "/", null, null, null)), Cancel);
        var inspect = await DockerCli.InspectAsync($"orvano-sb-{SandboxEnvironment.ExtraInstance}-{neighbour.SandboxId}");
        var neighbourAddress = inspect.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().Single().Value.GetProperty("IPAddress").GetString()!;
        try
        {
            foreach (var target in new[] { $"{postgres}:5432", $"{proxy}:2375", $"{guard}:2375", $"{mainExecutor}:8080", $"{thisExecutor}:8080", $"{neighbourAddress}:8080",
                "1.1.1.1:443", "169.254.169.254:80" })
            {
                var probe = JsonDocument.Parse((await SendAsync(client, request("/api/probe", $"tcp={Uri.EscapeDataString(target)}", "GET", 30_000, null, null))).Text);
                Assert.NotEqual("connected", probe.RootElement.GetProperty("tcp").GetString());
            }

            // The app reaches its proxy, and its fetch reaches the API route through it (AC-11's ORVANO_API_URL).
            var reach = (await SendAsync(client, request("/api/probe", "proxy=1", "GET", 30_000, null, null))).Text;
            Assert.True(JsonDocument.Parse(reach).RootElement.GetProperty("proxy").GetString() == "connected", $"the proxy: {reach}");
            var api = (await SendAsync(client, request("/api/probe", $"fetch={Uri.EscapeDataString("http://orvano.internal/v1/health")}", "GET", 30_000, null, null))).Text;
            Assert.True(JsonDocument.Parse(api).RootElement.GetProperty("status").GetInt32() == 200, $"the API route: {api}");

            foreach (var target in new[] { $"http://{postgres}:5432/", $"http://{neighbourAddress}:8080/", "http://10.0.0.1/" })
            {
                var text = (await SendAsync(client, request("/api/probe", $"fetch={Uri.EscapeDataString(target)}", "GET", 30_000, null, null))).Text;
                // fetch tunnels with CONNECT even for http targets, and undici reports the proxy's 403 as an error with no
                // status: a refusal fails fast and is not the probe's own 20 second timeout, which a direct connect would hit.
                var answer = JsonDocument.Parse(text).RootElement;
                var refused = answer.GetProperty("status").GetInt32() == 403
                    || (answer.GetProperty("status").GetInt32() == 0 && answer.GetProperty("name").GetString() != "TimeoutError"
                        && answer.GetProperty("ms").GetInt32() < 5_000);
                Assert.True(refused, $"{target}: {text}");
            }
        }
        finally
        {
            await client.ForgetProjectAsync(other, CancellationToken.None);
        }

        Assert.NotEqual(project, other);
    }

    /// <summary>AC-10, AC-13: a site instance is a run container, and its inspected configuration holds the run policy.</summary>
    private static async Task RunPolicyAsync(Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?, IReadOnlyDictionary<string, string>?,
        SandboxSiteRequest> request, ExecutorClient client)
    {
        var live = await SendAsync(client, request("/api/hello", null, "GET", 30_000, null, null));
        var inspect = await DockerCli.InspectAsync($"orvano-sb-{SandboxEnvironment.ExtraInstance}-{live.Head.SandboxId}");
        var host = inspect.GetProperty("HostConfig");
        var config = inspect.GetProperty("Config");
        Assert.Equal("10001:10001", config.GetProperty("User").GetString());
        Assert.Equal("run", config.GetProperty("Labels").GetProperty("orvano.sandbox").GetString());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.False(host.GetProperty("Privileged").GetBoolean());
        Assert.Equal(["ALL"], host.GetProperty("CapDrop").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("no-new-privileges:true", host.GetProperty("SecurityOpt").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("seccomp=builtin", host.GetProperty("SecurityOpt").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(512L * 1024 * 1024, host.GetProperty("Memory").GetInt64());
        Assert.Equal(512L * 1024 * 1024, host.GetProperty("MemorySwap").GetInt64());
        Assert.Equal(1_000_000_000L, host.GetProperty("NanoCpus").GetInt64());
        Assert.Equal(256L, host.GetProperty("PidsLimit").GetInt64());
        Assert.Equal("rw,nosuid,nodev,size=64m", host.GetProperty("Tmpfs").GetProperty("/tmp").GetString());
        var ulimit = host.GetProperty("Ulimits").EnumerateArray().Single();
        Assert.Equal(("nofile", 1024L, 1024L), (ulimit.GetProperty("Name").GetString(), ulimit.GetProperty("Soft").GetInt64(), ulimit.GetProperty("Hard").GetInt64()));
        var network = inspect.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().Single().Name;
        Assert.StartsWith($"orvano-sb-{SandboxEnvironment.ExtraInstance}-n-", network, StringComparison.Ordinal);
        Assert.True((await DockerCli.InspectAsync("--type", "network", network)).GetProperty("Internal").GetBoolean());
    }

    /// <summary>AC-13: a planted env value, header and body reach the app but never the executor's own log.</summary>
    private static async Task NothingPlantedLoggedAsync(ExecutorClient client, DotNet.Testcontainers.Containers.IContainer executor,
        Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?, IReadOnlyDictionary<string, string>?, SandboxSiteRequest> request)
    {
        var env = JsonDocument.Parse((await SendAsync(client, request("/api/env", $"name=PLANTED_SECRET&expect={Planted.Secret}", "GET", 30_000, null, null))).Text);
        Assert.True(env.RootElement.GetProperty("equals").GetBoolean());
        var body = Encoding.UTF8.GetBytes(Planted.Body);
        await using (var post = await client.SiteRequestAsync(request("/api/hello", null, "POST", 30_000,
            [new("Content-Type", "text/plain"), new("X-Planted", Planted.Header)], null), new MemoryStream(body), body.Length, Cancel))
        {
            Assert.Equal(200, post.Head.Status);
        }

        var (stdout, stderr) = await executor.GetLogsAsync(timestampsEnabled: false, ct: Cancel);
        foreach (var planted in new[] { Planted.Secret, Planted.Header, Planted.Body })
        {
            Assert.DoesNotContain(planted, stdout + stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>AC-10, AC-13: an instance with nothing in flight stops after <c>SiteIdleTimeout</c>; the next request is a cold start.</summary>
    private static async Task ScaleToZeroAsync(ExecutorClient client, string project, Func<string, string?, string, int, IReadOnlyList<SandboxHeader>?,
        IReadOnlyDictionary<string, string>?, SandboxSiteRequest> request, List<SandboxSiteLogLine> lines)
    {
        var last = await SendAsync(client, request("/api/hello", null, "GET", 30_000, null, null));
        var idle = await DrainUntilAsync(client, lines, l => l.Stream == "stopped" && l.Reason == "idle" && l.SandboxId == last.Head.SandboxId,
            TimeSpan.FromMinutes(3));
        Assert.Equal(project, idle.ProjectId);
        // The reaper writes the stopped line, then removes the container.
        var name = $"name=orvano-sb-{SandboxEnvironment.ExtraInstance}-{last.Head.SandboxId}";
        var gone = DateTime.UtcNow.AddSeconds(30);
        while ((await DockerCli.ListAsync("container", name)).Count > 0 && DateTime.UtcNow < gone)
        {
            await Task.Delay(500, Cancel);
        }

        Assert.Empty(await DockerCli.ListAsync("container", name));
        var cold = await SendAsync(client, request("/", null, "GET", 30_000, null, null));
        Assert.Equal(200, cold.Head.Status);
        Assert.True(cold.Head.ColdStart);
    }

    /// <summary>Drains the executor's site log into <paramref name="lines"/> until one matches, and answers it.</summary>
    private static async Task<SandboxSiteLogLine> DrainUntilAsync(ExecutorClient client, List<SandboxSiteLogLine> lines, Func<SandboxSiteLogLine, bool> match,
        TimeSpan? within = null)
    {
        var deadline = DateTimeOffset.UtcNow + (within ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            lines.AddRange((await client.DrainSiteLogsAsync(Cancel)).Lines);
            if (lines.FirstOrDefault(match) is { } found)
            {
                return found;
            }

            Assert.True(DateTimeOffset.UtcNow < deadline, "the expected site log line did not come");
            await Task.Delay(500, Cancel);
        }
    }

    /// <summary>The node22 starter, built for <paramref name="project"/> on this executor.</summary>
    private static async Task<string> BuildStarterAsync(ExecutorClient client, string project)
    {
        var runtime = FunctionRuntimes.Find("node22")!;
        using var folder = FunctionRuntimeTests.Folder(SandboxEnvironment.RepoRoot, "runtimes", "node22", "template");
        var result = await client.BuildAsync(new SandboxBuildRequest(project, "neighbour", runtime.Reference(Registry, FunctionRuntimes.ReleaseVersion),
            runtime.BuildCommand, runtime.StartCommand, new SandboxBuildLimits(1024, 1, 300_000)), folder, null, null, Cancel);
        Assert.True(result is { Status: "succeeded", ImageId: not null }, $"the starter build: {result.Reason} {result.ExitCode}");
        return result.ImageId!;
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
