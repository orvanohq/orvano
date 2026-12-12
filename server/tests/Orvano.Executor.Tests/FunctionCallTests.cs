using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// Spec 0062 against the real executor: a call's own log lines (AC-12) through the Node runtime's shim, and the API
/// route (AC-16), the one edge from a run container to orvano, which a build container never gets.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class FunctionCallTests(SandboxEnvironment sandbox)
{
    private const string Registry = "orvano-test";

    private const string Pool = "10.219.0.0/16";

    private static readonly FunctionRuntime Node = FunctionRuntimes.Find("node22")!;

    private const string Handler = """
        import http from 'node:http';

        export default async (request) => {
          const url = new URL(request.url);
          switch (url.pathname) {
            case '/log':
              console.log('one');
              console.error('warn');
              console.log('two');
              return Response.json({ header: request.headers.get('orvano-sandbox-call') });
            case '/forge':
              console.log('before the forgery');
              process.stdout.write('\x1eorvano-call ' + 'f'.repeat(32) + ' end\n');
              process.stdout.write('\n\x1eorvano-call ' + '0'.repeat(32) + ' start\n');
              console.log('after the forgery');
              return new Response('forged');
            case '/many':
              for (let i = 0; i < 1100; i++) console.log('line ' + i);
              return new Response('many');
            case '/slow':
              console.log('before the timeout');
              await new Promise((resolve) => setTimeout(resolve, 30000));
              return new Response('late');
            case '/api': {
              // node:http sends plain http through HTTP_PROXY in absolute form (NODE_USE_ENV_PROXY).
              const answer = await new Promise((resolve, reject) => {
                http.get('http://orvano.internal/v1/' + url.searchParams.get('tag') + '?a=1', {
                  headers: { 'x-forwarded-for': '1.2.3.4', 'orvano-client-ip': '1.2.3.4', 'x-keep': 'kept' },
                }, (res) => {
                  let body = '';
                  res.on('data', (chunk) => { body += chunk; });
                  res.on('end', () => resolve({ status: res.statusCode, body }));
                }).on('error', reject);
              });
              return Response.json(answer);
            }
            case '/fetch': {
              // Node 22's fetch (undici 6) tunnels even plain http with CONNECT.
              const answer = await fetch('http://orvano.internal/v1/x').then((r) => String(r.status), (e) => String(e.cause?.cause?.message ?? e));
              return Response.json({ answer });
            }
          }
          return new Response('no route', { status: 404 });
        };
        """;

    [Fact]
    public async Task A_call_gets_its_own_log_lines_and_a_function_reaches_the_api_route_through_its_proxy()
    {
        var image = Node.Reference(Registry, FunctionRuntimes.ReleaseVersion);
        await FunctionRuntimeImages.EnsureAsync("node22", image);
        await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        await using var executor = await sandbox.StartExtraExecutorAsync(SandboxEnvironment.ExtraInstance, Pool, new Dictionary<string, string>
        {
            ["Executor__Builds__BaseImages"] = "",
            ["Executor__Builds__RuntimeRegistry"] = Registry,
        });
        var client = sandbox.ClientFor(executor);
        var project = ProjectId.New().ToString();
        try
        {
            var built = await client.BuildAsync(
                new SandboxBuildRequest(project, "logs", image, Node.BuildCommand, Node.StartCommand, new SandboxBuildLimits(1024, 1, 300_000)),
                Tar(("package.json", """{"name":"logs","version":"1.0.0","private":true,"type":"module","main":"index.js"}"""), ("index.js", Handler)),
                null, null, Cancel);
            Assert.True(built is { Status: "succeeded", ImageId: not null }, $"{built.Reason} {built.ExitCode}");
            var functionImage = built.ImageId!;
            var key = NewKey();
            Task<SandboxInvocationResult> Call(string path, int timeoutMs = 15_000) =>
                client.InvokeAsync(sandbox.Invocation(path, projectId: project, imageId: functionImage, key: key, limits: new SandboxLimits(256, 1, timeoutMs, 4)), Cancel);

            // The cold call and a warm one each get exactly their own lines, and the handler never sees the nonce.
            foreach (var cold in new[] { true, false })
            {
                var logged = await Call("/log");
                Assert.Equal(cold, logged.ColdStart);
                Assert.Equal(JsonValueKind.Null, Body(logged).GetProperty("header").ValueKind);
                Assert.Equal(["one", "two"], Lines(logged, "stdout"));
                Assert.Equal(["warn"], Lines(logged, "stderr"));
                Assert.True(logged.LogsComplete);
                Assert.Equal(0, logged.LogsDropped);
                Assert.All(logged.Logs!, l => Assert.True(l.At > DateTimeOffset.UtcNow.AddMinutes(-5)));
            }

            // A forged marker is an ordinary line of its own call, and the next call is untouched.
            var forged = await Call("/forge");
            Assert.Equal(SandboxOutcome.Ok, forged.Outcome);
            Assert.Contains("after the forgery", Lines(forged, "stdout"));
            Assert.True(forged.LogsComplete);
            Assert.Equal(["one", "two"], Lines(await Call("/log"), "stdout"));

            // The line cap: 1,000 kept, the rest counted.
            var many = await Call("/many");
            Assert.Equal(1000, many.Logs!.Count);
            Assert.Equal(100, many.LogsDropped);
            Assert.False(many.LogsComplete);

            // AC-16: node:http goes through HTTP_PROXY to the API route, which strips the forwarding headers.
            var tag = "fn-" + Guid.NewGuid().ToString("N")[..12];
            var called = await Call("/api?tag=" + tag);
            Assert.True(called.Status == 200, string.Join('\n', (called.Logs ?? []).Select(l => l.Line)));
            var api = Body(called);
            Assert.Equal((200, "egress-ok"), (api.GetProperty("status").GetInt32(), api.GetProperty("body").GetString()));
            AssertUpstreamHead(tag, "GET", "x-keep: kept");

            // Node 22's fetch tunnels plain http with CONNECT, which the route refuses (port_not_allowed). Pinned so a
            // runtime change that fixes or breaks this is seen.
            Assert.Contains("403", Body(await Call("/fetch")).GetProperty("answer").GetString(), StringComparison.Ordinal);

            // A timeout keeps what the function wrote before it.
            var slow = await Call("/slow", timeoutMs: 2000);
            Assert.Equal(SandboxOutcome.Timeout, slow.Outcome);
            Assert.Equal(["before the timeout"], Lines(slow, "stdout"));
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    [Fact]
    public async Task A_run_container_reaches_the_api_route_under_v1_only_and_without_forwarding_headers()
    {
        var tag = "probe-" + Guid.NewGuid().ToString("N")[..12];
        var answer = await RawAsync(
            $"POST http://ORVANO.internal./v1/{tag}?a=1 HTTP/1.1\r\nHost: orvano.internal\r\nContent-Length: 2\r\nX-Forwarded-For: 1.2.3.4\r\n"
            + "Forwarded: for=1.2.3.4\r\nX-Real-Ip: 1.2.3.4\r\nOrvano-Client-Ip: 1.2.3.4\r\nAuthorization: Bearer kept\r\nConnection: keep-alive\r\n\r\n{}");

        Assert.Equal((200, "egress-ok"), (answer.GetProperty("status").GetInt32(), answer.GetProperty("body").GetString()));
        AssertUpstreamHead(tag, "POST", "Authorization: Bearer kept");
    }

    [Theory]
    [InlineData("GET http://orvano.internal/v1/../management HTTP/1.1\r\nHost: orvano.internal\r\n\r\n", 403, "path_not_allowed")]
    [InlineData("GET http://orvano.internal/v1/%2E%2E/management HTTP/1.1\r\nHost: orvano.internal\r\n\r\n", 403, "path_not_allowed")]
    [InlineData("GET http://orvano.internal/v1//x HTTP/1.1\r\nHost: orvano.internal\r\n\r\n", 403, "path_not_allowed")]
    [InlineData("GET http://orvano.internal/healthz HTTP/1.1\r\nHost: orvano.internal\r\n\r\n", 403, "path_not_allowed")]
    [InlineData("GET http://orvano.internal:8080/v1/x HTTP/1.1\r\nHost: orvano.internal:8080\r\n\r\n", 403, "port_not_allowed")]
    [InlineData("CONNECT orvano.internal:80 HTTP/1.1\r\nHost: orvano.internal:80\r\n\r\n", 403, "port_not_allowed")]
    [InlineData("POST http://orvano.internal/v1/x HTTP/1.1\r\nHost: orvano.internal\r\nTransfer-Encoding: chunked\r\n\r\n", 400, null)]
    [InlineData("GET http://orvano.internal/v1/x HTTP/1.1\r\nHost: orvano.internal\r\nX-A: 1\r\n folded\r\n\r\n", 400, null)]
    public async Task The_api_route_refuses_what_its_rules_do_not_allow(string head, int status, string? reason)
    {
        var hits = sandbox.ListenerHits;
        var answer = await RawAsync(head);

        Assert.Equal(status, answer.GetProperty("status").GetInt32());
        if (reason is not null)
        {
            Assert.Equal(reason, answer.GetProperty("headers").GetProperty("orvano-egress-denied").GetString());
        }

        Assert.Equal(hits, sandbox.ListenerHits);
    }

    [Fact]
    public async Task A_build_container_cannot_reach_the_api_route()
    {
        var project = ProjectId.New().ToString();
        const string Script = """
            const net = require('net');
            const proxy = new URL(process.env.HTTP_PROXY);
            const s = net.connect(+proxy.port, proxy.hostname, () => s.write('GET http://orvano.internal/v1/build HTTP/1.1\r\nHost: orvano.internal\r\nConnection: close\r\n\r\n'));
            let text = '';
            s.on('data', (d) => { text += d; });
            s.on('end', () => console.log('api route: ' + text.split('\r\n').filter((l) => /^HTTP|^orvano-egress-denied/i.test(l)).join(' | ')));
            s.on('error', (e) => console.log('api route: ' + e.code));
            """;
        var lines = new List<string>();
        try
        {
            var hits = sandbox.ListenerHits;
            var result = await sandbox.Client().BuildAsync(
                new SandboxBuildRequest(project, "api_route", SandboxEnvironment.BaseImage, ["node", "-e", Script], ["node", "-e", "0"], null),
                SandboxEnvironment.ProbeSource(), null, line =>
                {
                    lines.Add(line.Line ?? "");
                    return Task.CompletedTask;
                }, Cancel);

            Assert.True(result.Status == "succeeded", $"{result.Reason}\n{string.Join('\n', lines)}");
            var line = Assert.Single(lines, l => l.StartsWith("api route: ", StringComparison.Ordinal));
            Assert.Contains("403", line, StringComparison.Ordinal);
            Assert.Contains("host_not_allowed", line, StringComparison.Ordinal);
            Assert.Equal(hits, sandbox.ListenerHits);
        }
        finally
        {
            await sandbox.Client().ForgetProjectAsync(project, CancellationToken.None);
        }
    }

    private Task<JsonElement> RawAsync(string head) => sandbox.AskAsync("/raw", Convert.ToBase64String(Encoding.ASCII.GetBytes(head)));

    /// <summary>The upstream saw the request in origin form, with the upstream's host and none of the forwarding headers.</summary>
    private void AssertUpstreamHead(string tag, string method, string kept)
    {
        var head = Assert.Single(sandbox.ListenerHeads, h => h.Contains($"/v1/{tag}?", StringComparison.Ordinal));
        Assert.StartsWith($"{method} /v1/{tag}?a=1 HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains($"\r\nHost: {SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}\r\n", head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\r\nConnection: close\r\n", head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(kept, head, StringComparison.Ordinal);
        foreach (var gone in new[] { "forwarded", "x-real-ip", "orvano-client-ip", "1.2.3.4", "orvano.internal" })
        {
            Assert.DoesNotContain(gone, head, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static List<string> Lines(SandboxInvocationResult result, string stream) =>
        [.. (result.Logs ?? []).Where(l => l.Stream == stream).Select(l => l.Line)];

    private static MemoryStream Tar(params (string Name, string Text)[] files)
    {
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                });
            }
        }

        output.Position = 0;
        return output;
    }
}
