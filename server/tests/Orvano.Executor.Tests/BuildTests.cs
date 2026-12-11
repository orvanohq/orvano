using System.Formats.Tar;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>The build sandbox thickened (spec 0053, AC-5 and the build half of AC-9's inspection).</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class BuildTests(SandboxEnvironment sandbox) : IAsyncLifetime
{
    private readonly string _project = ProjectId.New().ToString();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await sandbox.Client().ForgetProjectAsync(_project, CancellationToken.None);

    [Fact]
    public async Task A_failing_command_ends_with_its_exit_code_and_commits_nothing()
    {
        var result = await BuildAsync("exit7", ["sh", "-c", "echo before; exit 7"]);

        Assert.Equal(("failed", "exit_code", 7L), (result.Result.Status, result.Result.Reason, result.Result.ExitCode));
        Assert.Contains(result.Lines, l => l.Line == "before");
        await AssertNothingLeftAsync("exit7");
    }

    [Fact]
    public async Task A_build_past_its_timeout_ends_with_timeout()
    {
        var result = await BuildAsync("slow", ["sleep", "60"], new SandboxBuildLimits(null, null, 2000));

        Assert.Equal(("failed", "timeout"), (result.Result.Status, result.Result.Reason));
        await AssertNothingLeftAsync("slow");
    }

    [Fact]
    public async Task A_build_past_its_memory_ends_with_out_of_memory()
    {
        var result = await BuildAsync("oom", ["node", "-e", "const a=[];for(;;)a.push(Buffer.alloc(1<<20,1))"], new SandboxBuildLimits(128, null, null));

        Assert.Equal(("failed", "out_of_memory"), (result.Result.Status, result.Result.Reason));
        await AssertNothingLeftAsync("oom");
    }

    [Fact]
    public async Task A_succeeded_build_commits_the_image_with_only_its_start_command_and_path()
    {
        var result = await BuildAsync("committed", ["sh", "-c", "echo built > /workspace/marker"]);
        var image = await DockerCli.InspectAsync(result.Result.ImageId!);
        var config = image.GetProperty("Config");

        Assert.Equal("succeeded", result.Result.Status);
        Assert.Equal("10001:10001", config.GetProperty("User").GetString());
        Assert.Equal("/workspace", config.GetProperty("WorkingDir").GetString());
        var entrypoint = config.GetProperty("Entrypoint");
        Assert.True(entrypoint.ValueKind is JsonValueKind.Null || entrypoint.EnumerateArray().All(e => e.GetString() is ""),
            $"Entrypoint {entrypoint}");
        Assert.Equal(["node", "/workspace/server.js"], config.GetProperty("Cmd").EnumerateArray().Select(e => e.GetString()));
        var baseEnv = (await DockerCli.InspectAsync(SandboxEnvironment.BaseImage)).GetProperty("Config").GetProperty("Env")
            .EnumerateArray().Select(e => e.GetString()!).ToHashSet();
        var leftover = config.GetProperty("Env").EnumerateArray().Select(e => e.GetString()!).Where(e => !baseEnv.Contains(e)).ToList();
        Assert.Contains("HTTPS_PROXY=", leftover);
        Assert.All(leftover, e => Assert.EndsWith("=", e, StringComparison.Ordinal));
        var labels = config.GetProperty("Labels");
        Assert.Equal("image", labels.GetProperty("orvano.sandbox").GetString());
        Assert.Equal(SandboxEnvironment.Instance, labels.GetProperty("orvano.instance").GetString());
        Assert.Equal(_project, labels.GetProperty("orvano.project").GetString());
        Assert.Contains($"orvano-sb-img/{SandboxEnvironment.Instance}/{_project}:committed",
            image.GetProperty("RepoTags").EnumerateArray().Select(t => t.GetString()));
        Assert.Empty(await DockerCli.ListAsync("container", $"name=orvano-sb-{SandboxEnvironment.Instance}-b-committed"));

        var run = await sandbox.Client().InvokeAsync(sandbox.Invocation("/read?path=/workspace/marker", projectId: _project, imageId: result.Result.ImageId, key: NewKey()), Cancel);
        Assert.Equal("built\n", Body(run).GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_running_build_container_has_the_hardened_build_shape()
    {
        var build = BuildAsync("inspected", ["sleep", "8"]);
        var name = $"orvano-sb-{SandboxEnvironment.Instance}-b-inspected";
        JsonElement? inspect = null;
        for (var i = 0; i < 40 && inspect is null; i++)
        {
            await Task.Delay(250, Cancel);
            if ((await DockerCli.ListAsync("container", $"name={name}")).Count > 0)
            {
                inspect = await DockerCli.InspectAsync(name);
            }
        }

        Assert.NotNull(inspect);
        Inspection.AssertHardened(inspect.Value, build: true, sandbox.Runtime);
        var config = inspect.Value.GetProperty("Config");
        Assert.Equal("/workspace", config.GetProperty("WorkingDir").GetString());
        Assert.Contains("HOME=/tmp", config.GetProperty("Env").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(1024, inspect.Value.GetProperty("HostConfig").GetProperty("PidsLimit").GetInt64());
        Assert.Equal("succeeded", (await build).Result.Status);
    }

    [Fact]
    public async Task The_workspace_is_owned_by_10001_with_no_setuid_bit()
    {
        var entries = new[]
        {
            new PaxTarEntry(TarEntryType.RegularFile, "server.js")
            {
                DataStream = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Probe", "server.js"))),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            },
            new PaxTarEntry(TarEntryType.RegularFile, "suid")
            {
                DataStream = new MemoryStream("#!/bin/sh\nid\n"u8.ToArray()),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.SetUser | UnixFileMode.OtherWrite,
                Uid = 0,
                Gid = 0,
            },
        };

        var result = await BuildAsync("owners", ["sh", "-c", "stat -c '%u:%g %a %n' /workspace /workspace/suid"], source: Tar(entries));

        Assert.Equal("succeeded", result.Result.Status);
        Assert.Contains(result.Lines, l => l.Line == "10001:10001 755 /workspace");
        Assert.Contains(result.Lines, l => l.Line == "10001:10001 500 /workspace/suid");
    }

    [Fact]
    public async Task A_long_line_is_cut_at_16_KiB_and_the_log_stops_at_its_cap_with_one_notice()
    {
        var result = await BuildAsync("loud", ["sh", "-c", "head -c 20000 /dev/zero | tr '\\0' a; echo; i=0; while [ $i -lt 160000 ]; do echo line-$i-padding-padding-padding-padding; i=$((i+1)); done"]);

        Assert.Equal("succeeded", result.Result.Status);
        Assert.Contains(result.Lines, l => l.Line?.Length == 16 * 1024 && l.Line.All(c => c == 'a'));
        Assert.Equal(1, result.Lines.Count(l => l is { Stream: "system", Line: "log truncated" }));
        Assert.InRange(result.Lines.Where(l => l.Stream != "system").Sum(l => (long)(l.Line?.Length ?? 0)), 5_000_000, 5 * 1024 * 1024);
    }

    [Fact]
    public async Task A_caller_that_reads_slowly_still_gets_every_line_of_a_log_larger_than_docker_keeps()
    {
        // About 4.4 MB, under the 5 MiB cap but more than the 2 MB json-file keeps (1m by 2): while the caller stalls,
        // the executor must keep reading Docker, or the lines that rotate away are lost (Docker 29 loses most of them).
        const int Count = 100_000;
        var result = await BuildAsync("slow_reader",
            ["sh", "-c", $"i=0; while [ $i -lt {Count} ]; do echo line-$i-padding-padding-padding; i=$((i+1)); done"],
            stallOnFirstLine: TimeSpan.FromSeconds(5));

        var logged = result.Lines.Where(l => l.Stream == "stdout").Select(l => l.Line).ToList();
        Assert.Equal("succeeded", result.Result.Status);
        Assert.DoesNotContain(result.Lines, l => l.Stream == "system");
        Assert.Equal(Count, logged.Count);
        Assert.Equal($"line-{Count - 1}-padding-padding-padding", logged[^1]);
    }

    [Fact]
    public async Task A_base_image_off_the_list_is_refused_before_anything_is_made()
    {
        var code = await ProblemAsync(() => BuildAsync("offlist", ["true"], baseImage: "alpine:3.20"));

        Assert.Equal("sandbox.base_image_not_allowed", code);
        await AssertNothingLeftAsync("offlist");
    }

    [Fact]
    public async Task A_bad_source_is_refused_before_anything_is_made()
    {
        var code = await ProblemAsync(() => BuildAsync("badsource", ["true"],
            source: Tar(new PaxTarEntry(TarEntryType.SymbolicLink, "passwd") { LinkName = "/etc/passwd" })));

        Assert.Equal("sandbox.source_invalid", code);
        await AssertNothingLeftAsync("badsource");
    }

    [Fact]
    public async Task A_build_id_already_built_answers_build_exists()
    {
        Assert.Equal("succeeded", (await BuildAsync("twice", ["true"])).Result.Status);

        Assert.Equal("sandbox.build_exists", await ProblemAsync(() => BuildAsync("twice", ["true"])));
    }

    [Fact]
    public async Task Out_of_range_build_limits_are_refused()
    {
        Assert.Equal("sandbox.limit_out_of_range", await ProblemAsync(() => BuildAsync("limits", ["true"], new SandboxBuildLimits(32, null, null))));
        Assert.Equal("sandbox.limit_out_of_range", await ProblemAsync(() => BuildAsync("limits", ["true"], new SandboxBuildLimits(null, 8, null))));
        Assert.Equal("sandbox.limit_out_of_range", await ProblemAsync(() => BuildAsync("limits", ["true"], new SandboxBuildLimits(null, null, 999))));
    }

    [Fact]
    public async Task A_build_reaches_only_its_own_allowlist()
    {
        var target = $"{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}";
        var script = "const net=require('net');const u=new URL(process.env.HTTP_PROXY);"
            + "const ask=(t,l)=>new Promise(r=>{const s=net.connect(+u.port,u.hostname,()=>s.write(`CONNECT ${t} HTTP/1.1\\r\\n\\r\\n`));"
            + "s.once('data',d=>{console.log(l+': '+d.toString().split('\\r\\n')[0]);s.destroy();r()});s.on('error',e=>{console.log(l+': error '+e.code);r()})});"
            + $"(async()=>{{await ask('{target}','allowed');await ask('example.com:443','denied')}})()";

        var result = await BuildAsync("egress", ["node", "-e", script]);

        Assert.Contains(result.Lines, l => l.Line?.StartsWith("allowed: HTTP/1.1 200", StringComparison.Ordinal) == true);
        Assert.Contains(result.Lines, l => l.Line?.StartsWith("denied: HTTP/1.1 403", StringComparison.Ordinal) == true);
    }

    private async Task<(SandboxBuildLine Result, List<SandboxBuildLine> Lines)> BuildAsync(string buildId, string[] command,
        SandboxBuildLimits? limits = null, string baseImage = SandboxEnvironment.BaseImage, Stream? source = null,
        TimeSpan? stallOnFirstLine = null)
    {
        var lines = new List<SandboxBuildLine>();
        using var tar = source ?? SandboxEnvironment.ProbeSource();
        var result = await sandbox.Client().BuildAsync(
            new SandboxBuildRequest(_project, buildId, baseImage, command, ["node", "/workspace/server.js"], limits),
            tar, async line =>
            {
                lines.Add(line);
                if (lines.Count == 1 && stallOnFirstLine is { } stall)
                {
                    await Task.Delay(stall, Cancel);
                }
            }, Cancel);
        return (result, lines);
    }

    private async Task AssertNothingLeftAsync(string buildId)
    {
        Assert.Empty(await DockerCli.ListAsync("container", $"name=orvano-sb-{SandboxEnvironment.Instance}-b-{buildId}"));
        Assert.Empty(await DockerCli.ListAsync("image", $"reference=orvano-sb-img/{SandboxEnvironment.Instance}/{_project}:{buildId}"));
    }

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
