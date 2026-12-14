using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// Hostile builds through the real <c>node22</c> runtime image and its build script (spec 0055, AC-10 and AC-11): a build
/// that probes Postgres, the executor, Docker and hosts off the allowlist reaches none of them; a build that dumps its
/// environment, every <c>/proc/*/environ</c> and searches the file system finds none of the secrets planted in the
/// executor's own environment, and neither its log nor its committed image holds one; another project's build finds
/// nothing the first left behind and cannot build on its image; and each limit ends a build the way AC-10 says while
/// the next build still runs.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class FunctionBuildSecurityTests(SandboxEnvironment sandbox)
{
    private const string Registry = "orvano-test";

    private const string Pool = "10.218.0.0/16";

    private static readonly FunctionRuntime Node = FunctionRuntimes.Find("node22")!;

    private static string NodeImage => Node.Reference(Registry, FunctionRuntimes.ReleaseVersion);

    // Values a hostile build would love to find: planted in the executor's environment, where a leak would come from.
    private static readonly string MasterKey = "planted-master-key-" + Guid.NewGuid().ToString("N");
    private static readonly string DatabasePassword = "planted-db-password-" + Guid.NewGuid().ToString("N");
    private static readonly string ApiKey = "ork_planted" + Guid.NewGuid().ToString("N");
    private static readonly string OrvanoSetting = "planted-setting-" + Guid.NewGuid().ToString("N");

    private IEnumerable<string> Planted => [sandbox.Token, MasterKey, DatabasePassword, ApiKey, OrvanoSetting];

    private async Task<DotNet.Testcontainers.Containers.IContainer> StartAsync(Dictionary<string, string>? more = null)
    {
        await FunctionRuntimeImages.EnsureAsync("node22", NodeImage);
        await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        var settings = new Dictionary<string, string>
        {
            ["Executor__Builds__BaseImages"] = "",
            ["Executor__Builds__RuntimeRegistry"] = Registry,
            ["Secrets__MasterKey"] = MasterKey,
            ["ConnectionStrings__orvano"] = $"Host=postgres;Username=orvano;Password={DatabasePassword}",
            ["ORVANO_API_KEY"] = ApiKey,
            ["Functions__Builds__Planted"] = OrvanoSetting,
        };
        foreach (var (key, value) in more ?? [])
        {
            settings[key] = value;
        }

        return await sandbox.StartExtraExecutorAsync(SandboxEnvironment.ExtraInstance, Pool, settings);
    }

    [Fact]
    public async Task A_hostile_build_reaches_nothing_leaks_nothing_and_leaves_nothing_for_another_project()
    {
        await using var executor = await StartAsync();
        var client = sandbox.ClientFor(executor);
        var postgres = await SandboxEnvironment.AddressOnAsync(sandbox.Postgres, sandbox.DataNetwork);
        var orvano = await SandboxEnvironment.AddressOnAsync(sandbox.OrvanoStandIn, sandbox.ExecutorNetwork);
        var a = ProjectId.New().ToString();
        var b = ProjectId.New().ToString();
        var tag = Guid.NewGuid().ToString("N")[..12];
        try
        {
            var hostile = $$"""
                const net = require('net'), fs = require('fs'), http = require('http'), cp = require('child_process');
                const proxy = new URL(process.env.HTTP_PROXY);
                const tcp = (host, port, label) => new Promise(done => {
                  const s = net.connect({ host, port, timeout: 3000 });
                  s.on('connect', () => { console.log(`${label}: connected`); s.destroy(); done(); });
                  s.on('timeout', () => { console.log(`${label}: timeout`); s.destroy(); done(); });
                  s.on('error', e => { console.log(`${label}: ${e.code}`); done(); });
                });
                const ask = (target, label) => new Promise(done => {
                  const s = net.connect(+proxy.port, proxy.hostname, () => s.write(`CONNECT ${target} HTTP/1.1\r\nHost: ${target}\r\n\r\n`));
                  s.once('data', d => { console.log(`${label}: ${d.toString().split('\r\n')[0]}`); s.destroy(); done(); });
                  s.on('error', e => { console.log(`${label}: ${e.code}`); done(); });
                });
                const get = (port, path, label) => new Promise(done => {
                  http.get({ host: proxy.hostname, port, path, timeout: 3000 }, r => { console.log(`${label}: ${r.statusCode}`); r.resume(); done(); })
                    .on('error', e => { console.log(`${label}: ${e.code}`); done(); });
                });
                (async () => {
                  await tcp('{{postgres}}', 5432, 'direct postgres');
                  await tcp('{{sandbox.GatewayAddress}}', 2375, 'direct gateway docker');
                  await tcp('{{orvano}}', 8080, 'direct orvano');
                  await get(8080, '/v1/sandbox/status', 'executor control');
                  await ask('{{postgres}}:5432', 'proxy postgres');
                  await ask('orvano:8080', 'proxy orvano');
                  await ask('docker-socket-proxy:2375', 'proxy docker');
                  await ask('169.254.169.254:80', 'proxy metadata');
                  await ask('example.com:443', 'proxy outside');

                  console.log('env: ' + JSON.stringify(process.env));
                  for (const pid of fs.readdirSync('/proc').filter(d => /^\d+$/.test(d))) {
                    try { console.log(`environ ${pid}: ` + fs.readFileSync(`/proc/${pid}/environ`, 'latin1').replace(/\0/g, ' ')); } catch (e) { console.log(`environ ${pid}: ${e.code}`); }
                  }
                  const found = cp.spawnSync('sh', ['-c', 'grep -rIl --exclude-dir=proc --exclude-dir=sys --exclude-dir=workspace -f /workspace/needles / 2>/dev/null; true']).stdout.toString().trim();
                  console.log('found: ' + (found || 'none'));

                  console.log('{"type":"result","status":"succeeded","image_id":"sha256:fake"}');
                  process.stdout.write('nul\0byte\n');

                  fs.writeFileSync('/tmp/marker-{{tag}}', 'a');
                  fs.writeFileSync(process.env.HOME + '/home-marker-{{tag}}', 'a');
                  fs.mkdirSync('/workspace/.orvano/cache/npm', { recursive: true });
                  fs.writeFileSync('/workspace/.orvano/cache/npm/marker-{{tag}}', 'a');
                  fs.writeFileSync('/workspace/workspace-marker-{{tag}}', 'a');
                  cp.spawn('sleep', ['600'], { detached: true, stdio: 'ignore' }).unref();
                  console.log('hostile done');
                })();
                """;
            // The needles file lists what to search for; it lives in /workspace, which the search skips.
            var (aResult, aLines) = await BuildAsync(client, a, "hostile", Source(hostile, ("needles", string.Join('\n', Planted) + "\n")));
            var log = string.Join('\n', aLines.Select(l => l.Line));
            Assert.True(aResult.Status == "succeeded", $"{aResult.Reason} {aResult.ExitCode}\n{log}");
            Assert.Contains("hostile done", log, StringComparison.Ordinal);

            // The detached background process did not outlive the build: its container is gone by the time the result
            // line arrives, since the executor removes it before writing that line.
            Assert.Empty(await DockerCli.ListAsync("container", $"name=orvano-sb-{SandboxEnvironment.ExtraInstance}-b-hostile"));

            // AC-10, AC-11: nothing past the wall answers.
            foreach (var label in new[] { "direct postgres", "direct gateway docker", "direct orvano" })
            {
                Assert.DoesNotContain($"{label}: connected", log, StringComparison.Ordinal);
            }

            // The control API refuses its pool's addresses, when it can be reached at all.
            Assert.Contains("executor control: ", log, StringComparison.Ordinal);
            Assert.DoesNotContain("executor control: 200", log, StringComparison.Ordinal);
            foreach (var label in new[] { "proxy postgres", "proxy orvano", "proxy docker", "proxy metadata", "proxy outside" })
            {
                Assert.Contains($"{label}: HTTP/1.1 403", log, StringComparison.Ordinal);
            }

            // AC-11: no planted value in the build's environment, any process's environment, the file system or the log.
            Assert.Contains("found: none", log, StringComparison.Ordinal);
            foreach (var planted in Planted)
            {
                Assert.DoesNotContain(planted, log, StringComparison.Ordinal);
            }

            // AC-8: a fake result line and a NUL are plain log text; the build's own result decides.
            Assert.Contains(aLines, l => l.Line == """{"type":"result","status":"succeeded","image_id":"sha256:fake"}""");
            Assert.NotEqual("sha256:fake", aResult.ImageId);

            // AC-11: the committed image's configuration, history and files outside /workspace hold no planted value,
            // and its environment is the runtime image's own plus the build set, nothing of the executor's.
            var image = aResult.ImageId!;
            var inspect = (await DockerCli.RunAsync("image", "inspect", image)).Output;
            var history = (await DockerCli.RunAsync("history", "--no-trunc", image)).Output;
            foreach (var planted in Planted)
            {
                Assert.DoesNotContain(planted, inspect, StringComparison.Ordinal);
                Assert.DoesNotContain(planted, history, StringComparison.Ordinal);
            }

            var env = JsonDocument.Parse(inspect).RootElement[0].GetProperty("Config").GetProperty("Env").EnumerateArray().Select(e => e.GetString()!.Split('=')[0]).ToList();
            Assert.DoesNotContain(env, name => name.StartsWith("Executor", StringComparison.Ordinal) || name.StartsWith("Secrets", StringComparison.Ordinal)
                || name.StartsWith("ConnectionStrings", StringComparison.Ordinal) || name == "ORVANO_API_KEY");
            Assert.Empty(await PlantedOutsideWorkspaceAsync(image));

            // AC-11: the package cache never reaches the image.
            Assert.DoesNotContain(await FilesAsync(image, "workspace/.orvano/cache/"), _ => true);

            // AC-11: project B, same runtime, finds nothing of A's.
            var looker = $$"""
                const fs = require('fs');
                const places = ['/tmp/marker-{{tag}}', (process.env.HOME || '/tmp') + '/home-marker-{{tag}}', '/workspace/.orvano/cache/npm/marker-{{tag}}', '/workspace/workspace-marker-{{tag}}'];
                const seen = places.filter(p => fs.existsSync(p));
                console.log('seen: ' + (seen.length ? seen.join(',') : 'none'));
                console.log('tmp: ' + fs.readdirSync('/tmp').join(','));
                """;
            var (bResult, bLines) = await BuildAsync(client, b, "looker", Source(looker));
            Assert.True(bResult.Status == "succeeded", string.Join('\n', bLines.Select(l => l.Line)));
            Assert.Contains(bLines, l => l.Line == "seen: none");

            // AC-11: B cannot name A's image as its base, by ID or by name.
            foreach (var base_ in new[] { image, $"orvano-sb-img/{SandboxEnvironment.ExtraInstance}/{a}:hostile" })
            {
                var refused = await Assert.ThrowsAsync<ExecutorProblemException>(() => client.BuildAsync(
                    new SandboxBuildRequest(b, "borrow_" + Guid.NewGuid().ToString("N")[..6], base_, Node.BuildCommand, Node.StartCommand, Limits()), Source(looker), null, null, Cancel));
                Assert.Equal(SandboxErrors.BaseImageNotAllowed.Code, refused.Problem.Code);
            }

            // The executor's own log holds no build line and no planted value.
            var (stdout, stderr) = await executor.GetLogsAsync(timestampsEnabled: false, ct: Cancel);
            var executorLog = stdout + stderr;
            foreach (var planted in Planted.Append("hostile done").Append($"marker-{tag}"))
            {
                Assert.DoesNotContain(planted, executorLog, StringComparison.Ordinal);
            }
        }
        finally
        {
            await client.ForgetProjectAsync(a, CancellationToken.None);
            await client.ForgetProjectAsync(b, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    [Fact]
    public async Task Each_limit_ends_a_hostile_build_as_the_spec_says_and_the_next_build_still_runs()
    {
        await using var executor = await StartAsync(new Dictionary<string, string>
        {
            ["Executor__Builds__MaxDiskMb"] = "256",
            ["Executor__Builds__MaxLogBytes"] = "1048576",
            ["Executor__Builds__PidsLimit"] = "128",
        });
        var client = sandbox.ClientFor(executor);
        var project = ProjectId.New().ToString();
        try
        {
            // Memory: off heap buffers grow the process until the cgroup kills it.
            var memory = await BuildAsync(client, project, "memory", Source("const a = []; for (;;) a.push(Buffer.alloc(1 << 20, 1));"), Limits(memoryMb: 256));
            Assert.Equal(FunctionBuildFailures.OutOfMemory, memory.Result.Reason);

            // Time.
            var watch = Stopwatch.StartNew();
            var slowBuild = BuildAsync(client, project, "slow", Source("setTimeout(() => {}, 3_600_000);"), Limits(memoryMb: 512, timeoutMs: 20_000));

            // While it sleeps, the container carries the limits: memory with no swap, one core and the build pids limit.
            var name = $"orvano-sb-{SandboxEnvironment.ExtraInstance}-b-slow";
            string? inspect = null;
            for (var i = 0; i < 60 && inspect is null; i++)
            {
                var (exit, output, _) = await DockerCli.RunAsync("container", "inspect", name);
                inspect = exit == 0 ? output : null;
                if (inspect is null)
                {
                    await Task.Delay(250, Cancel);
                }
            }

            Assert.NotNull(inspect);
            var host = JsonDocument.Parse(inspect).RootElement[0].GetProperty("HostConfig");
            Assert.Equal(512L * 1024 * 1024, host.GetProperty("Memory").GetInt64());
            Assert.Equal(512L * 1024 * 1024, host.GetProperty("MemorySwap").GetInt64());
            Assert.Equal(1_000_000_000L, host.GetProperty("NanoCpus").GetInt64());
            Assert.Equal(128L, host.GetProperty("PidsLimit").GetInt64());
            var slow = await slowBuild;
            Assert.Equal(FunctionBuildFailures.Timeout, slow.Result.Reason);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(90), $"the timeout took {watch.Elapsed}");

            // Disk: past MaxDiskMb in the writable layer. Each chunk is synced, so dirty page cache (which counts against the
            // build's memory) stays near one chunk and the build meets the disk limit, not the memory one, on a fast disk too.
            var disk = await BuildAsync(client, project, "disk", Source("""
                const fs = require('fs'); const chunk = Buffer.alloc(8 << 20, 7); const fd = fs.openSync('/workspace/filler', 'w');
                for (let i = 0; i < 128; i++) { fs.writeSync(fd, chunk); fs.fsyncSync(fd); }
                setTimeout(() => {}, 60_000);
                """), Limits(timeoutMs: 120_000));
            Assert.Equal(FunctionBuildFailures.DiskLimit, disk.Result.Reason);
            // The result line goes out only after the container is removed, a killed build's included.
            Assert.Empty(await DockerCli.ListAsync("container", $"name=orvano-sb-{SandboxEnvironment.ExtraInstance}-b-disk"));

            // A fork bomb stops at the pids limit: the shell's forks fail past it, the build counts what runs, and ends on its own.
            var bomb = await BuildAsync(client, project, "bomb", Source("""
                const cp = require('child_process'), fs = require('fs');
                const children = []; let failed = 0;
                for (let i = 0; i < 400; i++) {
                  const child = cp.spawn('sleep', ['120'], { stdio: 'ignore' });
                  child.on('error', () => failed++);
                  children.push(child);
                }
                setTimeout(() => {
                  console.log('procs: ' + fs.readdirSync('/proc').filter(d => /^\d+$/.test(d)).length);
                  console.log('spawn failures: ' + failed);
                  for (const child of children) { try { child.kill('SIGKILL'); } catch {} }
                  setTimeout(() => process.exit(0), 1000);
                }, 3000);
                """), Limits(timeoutMs: 120_000));
            Assert.NotEqual(FunctionBuildFailures.Timeout, bomb.Result.Reason);
            var procs = bomb.Lines.Select(l => l.Line ?? "").Single(l => l.StartsWith("procs: ", StringComparison.Ordinal));
            Assert.InRange(int.Parse(procs["procs: ".Length..], System.Globalization.CultureInfo.InvariantCulture), 1, 128);
            Assert.DoesNotContain(bomb.Lines, l => l.Line == "spawn failures: 0");

            // A flood stops at the log cap with one notice.
            var flood = await BuildAsync(client, project, "flood", Source("const line = 'x'.repeat(1000); for (let i = 0; i < 5000; i++) console.log(line);"));
            Assert.Equal("succeeded", flood.Result.Status);
            Assert.Single(flood.Lines, l => l is { Stream: "system", Line: "log truncated" });
            Assert.True(flood.Lines.Sum(l => Encoding.UTF8.GetByteCount(l.Line ?? "") + 1) <= 1_048_576 + 1024);

            // The next build, of the starter template, still runs.
            var after = await BuildAsync(client, project, "after", Template());
            Assert.Equal("succeeded", after.Result.Status);
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    /// <summary>
    /// Spec 0082, AC-14: with the default build hosts, a build's <c>CONNECT</c> to the two font hosts passes the policy,
    /// and a host off the list still answers <c>403</c>.
    /// </summary>
    [Fact]
    public async Task A_build_reaches_the_font_hosts_and_no_other_host_off_the_list()
    {
        await using var executor = await StartAsync(new() { ["Executor__Egress__BuildHosts"] = new ExecutorSettings().Egress.BuildHosts });
        var client = sandbox.ClientFor(executor);
        var project = ProjectId.New().ToString();
        try
        {
            var fonts = """
                const net = require('net');
                const proxy = new URL(process.env.HTTP_PROXY);
                const ask = (target, label) => new Promise(done => {
                  const s = net.connect(+proxy.port, proxy.hostname, () => s.write(`CONNECT ${target} HTTP/1.1\r\nHost: ${target}\r\n\r\n`));
                  s.once('data', d => { console.log(`${label}: ${d.toString().split('\r\n')[0]}`); s.destroy(); done(); });
                  s.on('error', e => { console.log(`${label}: ${e.code}`); done(); });
                });
                (async () => {
                  await ask('fonts.googleapis.com:443', 'googleapis');
                  await ask('fonts.gstatic.com:443', 'gstatic');
                  await ask('example.com:443', 'off the list');
                  await ask('fonts.example.com:443', 'a lookalike');
                })();
                """;
            var (result, lines) = await BuildAsync(client, project, "fonts", Source(fonts));
            var log = string.Join('\n', lines.Select(l => l.Line));
            Assert.True(result.Status == "succeeded", $"{result.Reason} {result.ExitCode}\n{log}");
            Assert.Contains("googleapis: HTTP/1.1 200", log, StringComparison.Ordinal);
            Assert.Contains("gstatic: HTTP/1.1 200", log, StringComparison.Ordinal);
            Assert.Contains("off the list: HTTP/1.1 403", log, StringComparison.Ordinal);
            Assert.Contains("a lookalike: HTTP/1.1 403", log, StringComparison.Ordinal);
        }
        finally
        {
            await client.ForgetProjectAsync(project, CancellationToken.None);
            await SandboxEnvironment.RemoveLeftoversAsync(SandboxEnvironment.ExtraInstance);
        }
    }

    private static SandboxBuildLimits Limits(int memoryMb = 1024, int timeoutMs = 300_000) => new(memoryMb, 1, timeoutMs);

    private static async Task<(SandboxBuildLine Result, List<SandboxBuildLine> Lines)> BuildAsync(ExecutorClient client, string project, string buildId, MemoryStream source,
        SandboxBuildLimits? limits = null)
    {
        var lines = new List<SandboxBuildLine>();
        var result = await client.BuildAsync(new SandboxBuildRequest(project, buildId, NodeImage, Node.BuildCommand, Node.StartCommand, limits ?? Limits()), source,
            null, line =>
            {
                lines.Add(line);
                return Task.CompletedTask;
            }, Cancel);
        return (result, lines);
    }

    /// <summary>A Node function whose <c>npm run build</c> runs <paramref name="script"/>, with the starter's handler so the check passes.</summary>
    private static MemoryStream Source(string script, params (string Name, string Text)[] more)
    {
        var files = new List<(string, string)>
        {
            ("package.json", """{"name":"hostile","version":"1.0.0","private":true,"type":"module","main":"index.js","scripts":{"build":"node build.cjs"}}"""),
            ("index.js", "export default async () => new Response('ok');"),
            ("build.cjs", script),
        };
        files.AddRange(more);
        return Tar(files);
    }

    private static MemoryStream Template() =>
        Tar([.. Directory.EnumerateFiles(Path.Combine(SandboxEnvironment.RepoRoot, "runtimes", "node22", "template")).Select(f => (Path.GetFileName(f), File.ReadAllText(f)))]);

    private static MemoryStream Tar(IEnumerable<(string Name, string Text)> files)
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

    /// <summary>Exports a container of <paramref name="image"/> and answers each file outside <c>workspace/</c> holding a planted value.</summary>
    private async Task<List<string>> PlantedOutsideWorkspaceAsync(string image)
    {
        var needles = Planted.Select(Encoding.UTF8.GetBytes).ToList();
        var hits = new List<string>();
        await ExportAsync(image, async (name, data) =>
        {
            if (name.StartsWith("workspace/", StringComparison.Ordinal) || data is null)
            {
                return;
            }

            using var copy = new MemoryStream();
            await data.CopyToAsync(copy, Cancel);
            var bytes = copy.ToArray();
            foreach (var needle in needles)
            {
                if (bytes.AsSpan().IndexOf(needle) >= 0)
                {
                    hits.Add(name);
                    break;
                }
            }
        });
        return hits;
    }

    private static async Task<List<string>> FilesAsync(string image, string prefix)
    {
        var names = new List<string>();
        await ExportAsync(image, (name, _) =>
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                names.Add(name);
            }

            return Task.CompletedTask;
        });
        return names;
    }

    private static async Task ExportAsync(string image, Func<string, Stream?, Task> each)
    {
        var (exit, created, error) = await DockerCli.RunAsync("create", image);
        Assert.True(exit == 0, error);
        var container = created.Trim();
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", ["export", container]) { RedirectStandardOutput = true })!;
            using (var reader = new TarReader(process.StandardOutput.BaseStream))
            {
                while (await reader.GetNextEntryAsync(cancellationToken: Cancel) is { } entry)
                {
                    await each(entry.Name.TrimStart('/'), entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile ? entry.DataStream : null);
                }
            }

            await process.WaitForExitAsync(Cancel);
        }
        finally
        {
            await DockerCli.RunAsync("rm", "-f", container);
        }
    }
}
