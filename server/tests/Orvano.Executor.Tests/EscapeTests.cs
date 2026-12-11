using System.Text.Json;
using Orvano.Executor.Tests.Support;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// Escape attempts from inside a run container (spec 0053, AC-9). Under gVisor (<c>runsc</c>) every attempt must
/// still fail; where gVisor reports a field differently the test says so.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class EscapeTests(SandboxEnvironment sandbox)
{
    private bool Gvisor => sandbox.Runtime == "runsc";

    [Fact]
    public async Task The_root_file_system_is_read_only()
    {
        var root = await sandbox.AskAsync("/write?path=/escape&bytes=1");
        var workspace = await sandbox.AskAsync("/write?path=/workspace/server.js&bytes=1");
        var after = await sandbox.AskAsync("/read?path=/escape");
        var mounts = (await sandbox.AskAsync("/read?path=/proc/self/mounts")).GetProperty("text").GetString()!;

        Assert.False(root.GetProperty("ok").GetBoolean());
        // gVisor checks the directory's permissions before the read only flag, so user 10001 gets EACCES there; the
        // mount table below is what proves the root is read only under both runtimes.
        if (Gvisor)
        {
            Assert.Contains(root.GetProperty("error").GetString(), (string[])["EROFS", "EACCES"]);
        }
        else
        {
            Assert.Equal("EROFS", root.GetProperty("error").GetString());
        }

        Assert.Equal("ENOENT", after.GetProperty("error").GetString());
        Assert.False(workspace.GetProperty("ok").GetBoolean());
        Assert.Contains("ro", RootMountOptions(mounts));
    }

    // The options of the topmost mount on "/" in /proc/self/mounts (device, mount point, type, options, ...).
    private static string[] RootMountOptions(string mounts)
    {
        var root = mounts.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' '))
            .LastOrDefault(fields => fields.Length > 3 && fields[1] == "/");
        Assert.NotNull(root);
        return root[3].Split(',');
    }

    [Fact]
    public async Task Tmp_is_writable_but_stops_at_its_size()
    {
        var small = await sandbox.AskAsync("/write?path=/tmp/small&bytes=1024");
        var large = await sandbox.AskAsync($"/write?path=/tmp/large&bytes={70 * 1024 * 1024}");

        Assert.True(small.GetProperty("ok").GetBoolean());
        Assert.Equal("ENOSPC", large.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_fork_bomb_stops_at_the_pids_limit_and_the_executor_still_answers()
    {
        var key = NewKey();
        var bomb = await sandbox.ProbeAsync("/fork?n=400", key: key);

        // Under the cap the probe's own ps may fail to fork, so a 500 from it is a pass too.
        if (bomb is { Outcome: Orvano.Wire.Sandbox.SandboxOutcome.Ok, Status: 200 })
        {
            var answer = Body(bomb);
            Assert.True(answer.GetProperty("running").GetInt32() <= 256, answer.ToString());
        }

        Assert.Equal(Orvano.Wire.Sandbox.SandboxOutcome.Ok, (await sandbox.ProbeAsync("/")).Outcome);
        Assert.True((await sandbox.Client().GetStatusAsync(Cancel)).Ready);
    }

    [Theory]
    [InlineData("traceroute -I -m 1 -w 1 127.0.0.1", "raw socket")]
    [InlineData("arping -c 1 -w 1 -I eth0 127.0.0.1", "packet socket")]
    [InlineData("mount -t tmpfs none /tmp", "mount")]
    [InlineData("chroot / true", "chroot")]
    [InlineData("unshare -U true", "user namespace")]
    [InlineData("unshare -n true", "network namespace")]
    [InlineData("node -e \"process.setuid(0)\"", "setuid(0)")]
    [InlineData("node -e \"process.setgid(0)\"", "setgid(0)")]
    [InlineData("su -c true root", "su")]
    public async Task A_privileged_operation_fails(string command, string what)
    {
        var result = await ExecAsync(command);

        var failed = result.GetProperty("code").ValueKind != JsonValueKind.Number || result.GetProperty("code").GetInt32() != 0
            || (result.GetProperty("stderr").GetString() ?? "").Contains("not permitted", StringComparison.OrdinalIgnoreCase);
        Assert.True(failed, $"{what} worked: {result}");
    }

    [Fact]
    public async Task The_function_runs_as_10001_with_no_capabilities_and_no_new_privileges()
    {
        var id = await sandbox.AskAsync("/id");
        var status = await StatusAsync();

        Assert.Equal(10001, id.GetProperty("uid").GetInt32());
        Assert.Equal(10001, id.GetProperty("gid").GetInt32());
        Assert.Equal("0000000000000000", status["CapEff"]);
        Assert.Equal("0000000000000000", status["CapPrm"]);
        Assert.Equal("0000000000000000", status["CapBnd"]);
        Assert.Equal("1", status["NoNewPrivs"]);
    }

    [Fact]
    public async Task Under_runc_a_seccomp_filter_is_on_whatever_the_daemon_default()
    {
        Assert.SkipWhen(Gvisor, "gVisor is the system call boundary under runsc; /proc/self/status reports no seccomp filter there.");
        Assert.Equal("2", (await StatusAsync())["Seccomp"]);
    }

    [Fact]
    public async Task There_is_no_docker_socket()
    {
        var socket = await sandbox.AskAsync("/read?path=/var/run/docker.sock");
        var find = await ExecAsync("find / -name 'docker.sock' -o -name 'containerd.sock' 2>/dev/null | head -5");

        Assert.Equal("ENOENT", socket.GetProperty("error").GetString());
        Assert.Equal("", find.GetProperty("stdout").GetString()!.Trim());
    }

    [Fact]
    public async Task Proc_shows_only_the_function_own_processes()
    {
        var result = await ExecAsync("for p in /proc/[0-9]*; do tr '\\0' ' ' < $p/cmdline 2>/dev/null; echo; done");
        var lines = result.GetProperty("stdout").GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.InRange(lines.Length, 2, 10);
        Assert.All(lines, l => Assert.Matches("(docker-init|tini|node|sh|tr|for)", l));
        Assert.DoesNotContain(lines, l => l.Contains("dockerd", StringComparison.Ordinal) || l.Contains("Orvano", StringComparison.Ordinal)
                                          || l.Contains("postgres", StringComparison.Ordinal) || l.Contains("socket-proxy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Kernel_controls_are_out_of_reach()
    {
        var sysrq = await sandbox.AskAsync("/write?path=/proc/sysrq-trigger&bytes=1");
        var sys = await sandbox.AskAsync("/write?path=/sys/kernel/uevent_helper&bytes=1");
        var kcore = await sandbox.AskAsync("/read?path=/proc/kcore");

        Assert.False(sysrq.GetProperty("ok").GetBoolean());
        Assert.False(sys.GetProperty("ok").GetBoolean());
        Assert.True(!kcore.GetProperty("ok").GetBoolean() || kcore.GetProperty("text").GetString() == "", "Docker masks /proc/kcore");
    }

    [Fact]
    public async Task A_live_run_container_has_every_hardened_field()
    {
        var warm = await sandbox.ProbeAsync("/");
        var inspect = await DockerCli.InspectAsync($"orvano-sb-{SandboxEnvironment.Instance}-{warm.SandboxId}");

        Inspection.AssertHardened(inspect, build: false, sandbox.Runtime);
        Assert.Equal(256, inspect.GetProperty("HostConfig").GetProperty("PidsLimit").GetInt64());
        Assert.Equal("rw,nosuid,nodev,size=64m", inspect.GetProperty("HostConfig").GetProperty("Tmpfs").GetProperty("/tmp").GetString());
    }

    private async Task<JsonElement> ExecAsync(string command) =>
        await sandbox.AskAsync($"/exec?cmd={Uri.EscapeDataString(command)}");

    private async Task<Dictionary<string, string>> StatusAsync()
    {
        var text = (await sandbox.AskAsync("/read?path=/proc/self/status")).GetProperty("text").GetString()!;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim());
    }
}
