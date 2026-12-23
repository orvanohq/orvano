using System.Net;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The one hardened container and network shape, and the field by field check behind it (spec 0053, AC-4).</summary>
public sealed class SandboxPolicyTests
{
    private const string Project = "prj_01m9k3hhx7e17rphgf4gyakzxx";
    private static readonly IPNetwork Subnet = IPNetwork.Parse("10.213.4.0/24");

    [Fact]
    public void A_run_container_is_built_hardened()
    {
        var body = Policy().Container(Plan(SandboxKind.Run));
        var h = body.HostConfig!;

        Assert.Equal("10001:10001", body.User);
        Assert.True(h.ReadonlyRootfs);
        Assert.False(h.Privileged);
        Assert.Equal(["ALL"], h.CapDrop);
        Assert.Equal(["no-new-privileges:true", "seccomp=builtin"], h.SecurityOpt);
        Assert.Equal("runc", h.Runtime);
        Assert.Equal(256 * 1024L * 1024, h.Memory);
        Assert.Equal(h.Memory, h.MemorySwap);
        Assert.Equal(500_000_000, h.NanoCpus);
        Assert.Equal(256, h.PidsLimit);
        Assert.True(h.Init);
        Assert.Null(h.Binds);
        Assert.Null(h.Mounts);
        Assert.Null(h.PortBindings);
        Assert.Equal("rw,nosuid,nodev,size=64m", h.Tmpfs!["/tmp"]);
        Assert.Contains("ORVANO_SANDBOX=1", body.Env!);
        Assert.Contains("HTTPS_PROXY=http://10.213.4.2:3128", body.Env!);
        Assert.Equal("10.213.4.3", body.NetworkingConfig!.EndpointsConfig.Values.Single().IPAMConfig!.IPv4Address);
        Assert.Equal("1m", h.LogConfig!.Config["max-size"]);
    }

    [Fact]
    public void A_build_container_differs_only_where_the_spec_says()
    {
        var body = Policy().Container(Plan(SandboxKind.Build));

        Assert.False(body.HostConfig!.ReadonlyRootfs);
        Assert.Equal("/workspace", body.WorkingDir);
        Assert.Equal(1024, body.HostConfig.PidsLimit);
        Assert.Contains("HOME=/tmp", body.Env!);
        Assert.Equal("build", body.Labels![Naming.SandboxLabel]);
        Assert.Equal("16m", body.HostConfig.LogConfig!.Config["max-size"]);
        Assert.Equal("2", body.HostConfig.LogConfig.Config["max-file"]);
    }

    [Fact]
    public void A_build_never_writes_a_file_past_its_disk_cap_and_asks_docker_to_hold_the_whole_layer_when_it_can()
    {
        var policy = Policy();
        var plan = Plan(SandboxKind.Build);
        var plain = policy.Container(plan).HostConfig!;
        var held = policy.Container(plan with { DiskQuota = true }).HostConfig!;

        Assert.Equal(new DockerUlimit("fsize", 2048L << 20, 2048L << 20), plain.Ulimits!.Single(l => l.Name == "fsize"));
        Assert.Null(plain.StorageOpt);
        Assert.Equal("2048m", held.StorageOpt!["size"]);
        Assert.DoesNotContain(policy.Container(Plan(SandboxKind.Run)).HostConfig!.Ulimits!, l => l.Name == "fsize");

        // A run never asks for it, and a build's body must say what its plan says.
        Assert.Null(policy.Container(Plan(SandboxKind.Run) with { DiskQuota = true }).HostConfig!.StorageOpt);
        Assert.Throws<SandboxPolicyException>(() => policy.Check(policy.Container(plan), plan with { DiskQuota = true }));
    }

    [Fact]
    public void A_build_with_the_run_log_size_and_a_run_with_the_build_log_size_are_refused()
    {
        var policy = Policy();
        foreach (var (kind, size) in new[] { (SandboxKind.Build, "1m"), (SandboxKind.Run, "16m") })
        {
            var plan = Plan(kind);
            var body = policy.Container(plan);
            var strayed = body with
            {
                HostConfig = body.HostConfig! with { LogConfig = new LogConfig("json-file", new() { ["max-size"] = size, ["max-file"] = "2" }) },
            };
            Assert.Throws<SandboxPolicyException>(() => policy.Check(strayed, plan));
        }
    }

    public static TheoryData<string> Mutations => [.. MutationsOf().Keys];

    [Theory]
    [MemberData(nameof(Mutations))]
    public void A_body_that_strays_from_the_hardened_shape_is_refused(string field)
    {
        var policy = Policy();
        var plan = Plan(SandboxKind.Run);
        var body = MutationsOf()[field](policy.Container(plan));

        Assert.Throws<SandboxPolicyException>(() => policy.Check(body, plan));
    }

    [Theory]
    [InlineData("PORT")]
    [InlineData("path")]
    [InlineData("Http_Proxy")]
    [InlineData("no_proxy")]
    [InlineData("HOME")]
    [InlineData("ORVANO_SANDBOX")]
    [InlineData("orvano_sandbox_token")]
    public void A_function_cannot_set_a_reserved_variable(string name)
    {
        Assert.True(SandboxEnv.IsReserved(name));
        var policy = Policy();
        Assert.Throws<SandboxPolicyException>(() => policy.Container(Plan(SandboxKind.Run) with
        {
            Env = new Dictionary<string, string> { [name] = "x" },
        }));
    }

    [Fact]
    public void A_function_variable_is_appended_after_the_fixed_ones()
    {
        var body = Policy().Container(Plan(SandboxKind.Run) with { Env = new Dictionary<string, string> { ["API_KEY"] = "k" } });

        Assert.Equal("API_KEY=k", body.Env![^1]);
    }

    [Fact]
    public void A_project_network_is_internal_with_no_gateway_and_only_the_two_options()
    {
        var body = Policy().Network(Project, Subnet);

        Assert.True(body.Internal);
        Assert.False(body.Attachable);
        Assert.False(body.EnableIPv6);
        Assert.Null(body.IPAM!.Config.Single().Gateway);
        Assert.Equal("true", body.Options!["com.docker.network.bridge.inhibit_ipv4"]);
        Assert.Equal(2, body.Options.Count);
    }

    [Fact]
    public void A_network_body_that_strays_is_refused()
    {
        var policy = Policy();
        var good = policy.Network(Project, Subnet);

        Assert.Throws<SandboxPolicyException>(() => policy.CheckNetwork(good with { Internal = false }, Project, Subnet));
        Assert.Throws<SandboxPolicyException>(() => policy.CheckNetwork(good with { Attachable = true }, Project, Subnet));
        Assert.Throws<SandboxPolicyException>(() =>
            policy.CheckNetwork(good with { IPAM = new NetworkIpam("default", [new NetworkIpamPool(Subnet.ToString(), "10.213.4.1")]) }, Project, Subnet));
        Assert.Throws<SandboxPolicyException>(() => policy.CheckNetwork(good, Project, IPNetwork.Parse("192.168.0.0/24")));
        Assert.Throws<SandboxPolicyException>(() =>
            policy.CheckNetwork(good with { Options = new() { ["com.docker.network.bridge.inhibit_ipv4"] = "false", ["com.docker.network.bridge.enable_icc"] = "true" } }, Project, Subnet));
    }

    private static Dictionary<string, Func<ContainerCreateBody, ContainerCreateBody>> MutationsOf() => new()
    {
        ["privileged"] = b => b with { HostConfig = b.HostConfig! with { Privileged = true } },
        ["writable root"] = b => b with { HostConfig = b.HostConfig! with { ReadonlyRootfs = false } },
        ["cap add"] = b => b with { HostConfig = b.HostConfig! with { CapAdd = ["SYS_ADMIN"] } },
        ["cap drop"] = b => b with { HostConfig = b.HostConfig! with { CapDrop = [] } },
        ["seccomp unconfined"] = b => b with { HostConfig = b.HostConfig! with { SecurityOpt = ["no-new-privileges:true", "seccomp=unconfined"] } },
        ["seccomp dropped"] = b => b with { HostConfig = b.HostConfig! with { SecurityOpt = ["no-new-privileges:true"] } },
        ["apparmor unconfined"] = b => b with { HostConfig = b.HostConfig! with { SecurityOpt = ["no-new-privileges:true", "seccomp=builtin", "apparmor=unconfined"] } },
        ["bind"] = b => b with { HostConfig = b.HostConfig! with { Binds = ["/var/run/docker.sock:/var/run/docker.sock"] } },
        ["mount"] = b => b with { HostConfig = b.HostConfig! with { Mounts = [new DockerMount("bind", "/", "/host", false)] } },
        ["device"] = b => b with { HostConfig = b.HostConfig! with { Devices = [new DockerDevice("/dev/kmsg", "/dev/kmsg", "rwm")] } },
        ["port"] = b => b with { HostConfig = b.HostConfig! with { PortBindings = new() { ["8080/tcp"] = [new PortBinding(null, "8080")] } } },
        ["publish all"] = b => b with { HostConfig = b.HostConfig! with { PublishAllPorts = true } },
        ["host network"] = b => b with { HostConfig = b.HostConfig! with { NetworkMode = "host" } },
        ["host pid"] = b => b with { HostConfig = b.HostConfig! with { PidMode = "host" } },
        ["host ipc"] = b => b with { HostConfig = b.HostConfig! with { IpcMode = "host" } },
        ["host uts"] = b => b with { HostConfig = b.HostConfig! with { UTSMode = "host" } },
        ["userns host"] = b => b with { HostConfig = b.HostConfig! with { UsernsMode = "host" } },
        ["host cgroupns"] = b => b with { HostConfig = b.HostConfig! with { CgroupnsMode = "host" } },
        ["runtime"] = b => b with { HostConfig = b.HostConfig! with { Runtime = "nvidia" } },
        ["no memory"] = b => b with { HostConfig = b.HostConfig! with { Memory = 0, MemorySwap = 0 } },
        ["swap"] = b => b with { HostConfig = b.HostConfig! with { MemorySwap = -1 } },
        ["cpus"] = b => b with { HostConfig = b.HostConfig! with { NanoCpus = 4_000_000_000 } },
        ["pids"] = b => b with { HostConfig = b.HostConfig! with { PidsLimit = -1 } },
        ["oom kill disable"] = b => b with { HostConfig = b.HostConfig! with { OomKillDisable = true } },
        ["restart"] = b => b with { HostConfig = b.HostConfig! with { RestartPolicy = new RestartPolicy("always") } },
        ["sysctl"] = b => b with { HostConfig = b.HostConfig! with { Sysctls = new() { ["net.ipv4.ip_forward"] = "1" } } },
        ["extra hosts"] = b => b with { HostConfig = b.HostConfig! with { ExtraHosts = ["host.docker.internal:host-gateway"] } },
        ["dns"] = b => b with { HostConfig = b.HostConfig! with { Dns = ["8.8.8.8"] } },
        ["volumes from"] = b => b with { HostConfig = b.HostConfig! with { VolumesFrom = ["orvano"] } },
        ["links"] = b => b with { HostConfig = b.HostConfig! with { Links = ["orvano:orvano"] } },
        ["group add"] = b => b with { HostConfig = b.HostConfig! with { GroupAdd = ["0"] } },
        ["tmpfs"] = b => b with { HostConfig = b.HostConfig! with { Tmpfs = new() { ["/tmp"] = "rw,exec,size=64m" } } },
        ["shm"] = b => b with { HostConfig = b.HostConfig! with { ShmSize = 1L << 30 } },
        ["no init"] = b => b with { HostConfig = b.HostConfig! with { Init = false } },
        ["ulimits"] = b => b with { HostConfig = b.HostConfig! with { Ulimits = [new DockerUlimit("nofile", 1_000_000, 1_000_000)] } },
        ["storage"] = b => b with { HostConfig = b.HostConfig! with { StorageOpt = new() { ["size"] = "2048m" } } },
        ["log config"] = b => b with { HostConfig = b.HostConfig! with { LogConfig = new LogConfig("json-file", []) } },
        ["root user"] = b => b with { User = "0:0" },
        ["image"] = b => b with { Image = "alpine" },
        ["tty"] = b => b with { Tty = true },
        ["cmd"] = b => b with { Cmd = ["sh", "-c", "id"] },
        ["entrypoint"] = b => b with { Entrypoint = ["/bin/sh"] },
        ["hostname"] = b => b with { Hostname = "orvano" },
        ["labels"] = b => b with { Labels = new() { [Naming.SandboxLabel] = "run" } },
        ["proxy off"] = b => b with { Env = [.. b.Env!.Select(e => e.StartsWith("HTTPS_PROXY=", StringComparison.Ordinal) ? "HTTPS_PROXY=" : e)] },
        ["extra env"] = b => b with { Env = [.. b.Env!, "PATH=/evil"] },
        ["second network"] = b => b with
        {
            NetworkingConfig = new NetworkingConfig(new(b.NetworkingConfig!.EndpointsConfig) { ["bridge"] = new EndpointSettings() }),
        },
        ["other address"] = b => b with
        {
            NetworkingConfig = new NetworkingConfig(b.NetworkingConfig!.EndpointsConfig.ToDictionary(
                e => e.Key, _ => new EndpointSettings { IPAMConfig = new EndpointIpamConfig("10.213.4.2") })),
        },
    };

    private static SandboxPolicy Policy()
    {
        var options = Settings.Options();
        return new SandboxPolicy(options, new Naming(options));
    }

    private static ContainerPlan Plan(SandboxKind kind)
    {
        var naming = new Naming(Settings.Options());
        return new ContainerPlan
        {
            Kind = kind,
            Name = kind == SandboxKind.Build ? naming.Build("bld_1") : naming.NewRun(),
            ProjectId = Project,
            Image = "sha256:" + new string('a', 64),
            Network = naming.Network(Project),
            Address = IPAddress.Parse("10.213.4.3"),
            ProxyAddress = IPAddress.Parse("10.213.4.2"),
            MemoryMb = 256,
            Cpus = 0.5,
            Cmd = ["node", "server.js"],
        };
    }
}
