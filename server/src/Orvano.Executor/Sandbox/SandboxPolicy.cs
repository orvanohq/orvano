using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>The inputs of one sandbox container.</summary>
internal sealed record ContainerPlan
{
    public required SandboxKind Kind { get; init; }
    public required string Name { get; init; }
    public required string ProjectId { get; init; }
    public required string Image { get; init; }
    public required string Network { get; init; }
    public required IPAddress Address { get; init; }
    public required IPAddress ProxyAddress { get; init; }
    public required int MemoryMb { get; init; }
    public required double Cpus { get; init; }
    public required IReadOnlyList<string> Cmd { get; init; }

    /// <summary>Whether Docker is asked to hold a build's writable layer to <c>Builds:MaxDiskMb</c> (<see cref="BuildDiskQuota"/>).</summary>
    public bool DiskQuota { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
}

/// <summary>
/// The only builder of sandbox container and network bodies (spec 0053, AC-4): it builds the one hardened shape and
/// then checks every body field by field against it before Docker sees it. A body that strays is refused, so a bug
/// elsewhere can never send a weaker container.
/// </summary>
internal sealed class SandboxPolicy(IOptions<ExecutorSettings> options, Naming naming)
{
    public const string User = "10001:10001";
    public const int AppPort = 8080;
    public const long ShmBytes = 16L * 1024 * 1024;

    private static readonly string[] NetworkOptionKeys =
        ["com.docker.network.bridge.enable_icc", "com.docker.network.bridge.inhibit_ipv4"];

    private ExecutorSettings Settings => options.Value;

    public ContainerCreateBody Container(ContainerPlan plan)
    {
        var s = Settings;
        var env = FixedEnv(plan);
        foreach (var (name, value) in plan.Env ?? new Dictionary<string, string>())
        {
            env.Add($"{name}={value}");
        }

        var build = plan.Kind == SandboxKind.Build;
        var memory = plan.MemoryMb * 1024L * 1024;
        var tmp = build ? s.Builds.TmpSizeMb : s.Sandbox.TmpSizeMb;
        var body = new ContainerCreateBody
        {
            Image = plan.Image,
            User = User,
            Hostname = "sandbox",
            WorkingDir = build ? "/workspace" : null,
            Env = env,
            Cmd = [.. plan.Cmd],
            Entrypoint = [""],
            Labels = naming.Labels(build ? "build" : "run", plan.ProjectId),
            HostConfig = new HostConfig
            {
                Privileged = false,
                ReadonlyRootfs = !build,
                Tmpfs = new() { ["/tmp"] = $"rw,nosuid,nodev,size={tmp.ToString(CultureInfo.InvariantCulture)}m" },
                ShmSize = ShmBytes,
                CapDrop = ["ALL"],
                SecurityOpt = ["no-new-privileges:true", "seccomp=builtin"],
                NetworkMode = plan.Network,
                Runtime = s.Sandbox.Runtime,
                Init = true,
                Memory = memory,
                MemorySwap = memory,
                NanoCpus = (long)Math.Round(plan.Cpus * 1_000_000_000),
                PidsLimit = build ? s.Builds.PidsLimit : s.Sandbox.PidsLimit,
                Ulimits = Ulimits(build),
                StorageOpt = build && plan.DiskQuota ? new() { ["size"] = DiskSize() } : null,
                OomScoreAdj = 500,
                RestartPolicy = new RestartPolicy("no"),
                AutoRemove = false,
                LogConfig = new LogConfig("json-file", new() { ["max-size"] = LogFileSize(build), ["max-file"] = "2" }),
            },
            NetworkingConfig = new NetworkingConfig(new()
            {
                [plan.Network] = new EndpointSettings { IPAMConfig = new EndpointIpamConfig(plan.Address.ToString()) },
            }),
        };

        Check(body, plan);
        return body;
    }

    /// <summary>1,024 open files, and for a build no single file past its disk cap (spec 0101, AC-5), whatever Docker's storage driver.</summary>
    private List<DockerUlimit> Ulimits(bool build)
    {
        var files = new DockerUlimit("nofile", 1024, 1024);
        var size = Settings.Builds.MaxDiskMb * 1024L * 1024;
        return build ? [files, new DockerUlimit("fsize", size, size)] : [files];
    }

    private string DiskSize() => Settings.Builds.MaxDiskMb.ToString(CultureInfo.InvariantCulture) + "m";

    /// <summary>The variables the sandbox sets itself, in order, before the function's own.</summary>
    private List<string> FixedEnv(ContainerPlan plan)
    {
        var proxy = $"http://{plan.ProxyAddress}:{Settings.Egress.Port.ToString(CultureInfo.InvariantCulture)}";
        var env = new List<string>
        {
            $"PORT={AppPort.ToString(CultureInfo.InvariantCulture)}",
            $"HTTP_PROXY={proxy}",
            $"HTTPS_PROXY={proxy}",
            $"http_proxy={proxy}",
            $"https_proxy={proxy}",
            "NO_PROXY=",
            "no_proxy=",
            "ORVANO_SANDBOX=1",
        };
        if (plan.Kind == SandboxKind.Build)
        {
            env.Add("HOME=/tmp");
        }

        return env;
    }

    /// <summary>
    /// The json-file size per log file: <c>1m</c> for a run, <c>16m</c> for a build. A build's log is read live and is all
    /// a caller sees of it, so its file must hold far more than a reader can fall behind by: Docker drops what rotates
    /// away from a follower (Docker 29 ends the follow), and two files of 16 MB leave a lag of 16 MB before a line is lost.
    /// </summary>
    public static string LogFileSize(bool build) => build ? "16m" : "1m";

    /// <summary>Refuses any body that is not exactly the shape <see cref="Container"/> builds for this plan.</summary>
    public void Check(ContainerCreateBody body, ContainerPlan plan)
    {
        var s = Settings;
        var build = plan.Kind == SandboxKind.Build;
        var h = body.HostConfig ?? throw Refuse("HostConfig");
        var memory = plan.MemoryMb * 1024L * 1024;
        var tmp = build ? s.Builds.TmpSizeMb : s.Sandbox.TmpSizeMb;

        Require(body.Image == plan.Image, "Image");
        Require(body.User == User, "User");
        Require(body.Hostname == "sandbox", "Hostname");
        Require(body.WorkingDir == (build ? "/workspace" : null), "WorkingDir");
        Require(body.Entrypoint is [""], "Entrypoint");
        Require(body.Cmd is not null && body.Cmd.SequenceEqual(plan.Cmd, StringComparer.Ordinal), "Cmd");
        Require(!body.AttachStdin && !body.AttachStdout && !body.AttachStderr && !body.Tty && !body.OpenStdin && !body.NetworkDisabled, "attach and tty");
        Require(body.Labels is { Count: 3 } labels
                && labels.GetValueOrDefault(Naming.SandboxLabel) == (build ? "build" : "run")
                && labels.GetValueOrDefault(Naming.InstanceLabel) == naming.Instance
                && labels.GetValueOrDefault(Naming.ProjectLabel) == plan.ProjectId, "Labels");
        Require(plan.Name.StartsWith(naming.Prefix + (build ? "b-" : "r-"), StringComparison.Ordinal), "name");
        Require(plan.Network == naming.Network(plan.ProjectId), "network");
        Require(body.Env is not null && EnvIsSafe(body.Env, plan), "Env");

        Require(!h.Privileged, "Privileged");
        Require(h.ReadonlyRootfs == !build, "ReadonlyRootfs");
        Require(h.Tmpfs is { Count: 1 } t && t.GetValueOrDefault("/tmp") == $"rw,nosuid,nodev,size={tmp.ToString(CultureInfo.InvariantCulture)}m", "Tmpfs");
        Require(h.ShmSize == ShmBytes, "ShmSize");
        Require(h.CapAdd is null or [], "CapAdd");
        Require(h.CapDrop is ["ALL"], "CapDrop");
        Require(h.SecurityOpt is ["no-new-privileges:true", "seccomp=builtin"], "SecurityOpt");
        Require(h.Binds is null && h.Mounts is null && h.Devices is null && h.VolumesFrom is null && h.Links is null
                && h.ExtraHosts is null && h.Dns is null && h.Sysctls is null && h.PortBindings is null
                && h.GroupAdd is null && !h.PublishAllPorts, "mounts, devices, ports and host entries");
        Require(h.NetworkMode == plan.Network, "NetworkMode");
        Require(IsPrivate(h.PidMode) && IsPrivate(h.IpcMode) && IsPrivate(h.UTSMode) && h.UsernsMode is null or "" && IsPrivate(h.CgroupnsMode),
            "namespace modes");
        Require(h.Runtime == s.Sandbox.Runtime, "Runtime");
        Require(h.Init == true, "Init");
        Require(h.Memory == memory && h.MemorySwap == memory && memory > 0, "Memory");
        Require(h.NanoCpus == (long)Math.Round(plan.Cpus * 1_000_000_000) && h.NanoCpus > 0, "NanoCpus");
        Require(h.PidsLimit == (build ? s.Builds.PidsLimit : s.Sandbox.PidsLimit), "PidsLimit");
        Require(h.Ulimits is not null && h.Ulimits.SequenceEqual(Ulimits(build)), "Ulimits");
        Require(build && plan.DiskQuota ? h.StorageOpt is { Count: 1 } o && o.GetValueOrDefault("size") == DiskSize() : h.StorageOpt is null, "StorageOpt");
        Require(h.OomScoreAdj == 500 && h.OomKillDisable is null, "OomScoreAdj");
        Require(h.RestartPolicy is { Name: "no" } && !h.AutoRemove, "RestartPolicy");
        Require(h.LogConfig is { Type: "json-file", Config.Count: 2 } log
                && log.Config.GetValueOrDefault("max-size") == LogFileSize(build) && log.Config.GetValueOrDefault("max-file") == "2", "LogConfig");
        Require(body.NetworkingConfig?.EndpointsConfig is { Count: 1 } endpoints
                && endpoints.TryGetValue(plan.Network, out var endpoint)
                && endpoint.IPAMConfig?.IPv4Address == plan.Address.ToString()
                && endpoint.IPAddress is null && endpoint.NetworkID is null, "NetworkingConfig");
    }

    /// <summary>The project network's create body (spec 0053, AC-3).</summary>
    public NetworkCreateBody Network(string projectId, IPNetwork subnet)
    {
        var body = new NetworkCreateBody
        {
            Name = naming.Network(projectId),
            Driver = "bridge",
            Internal = true,
            Attachable = false,
            EnableIPv6 = false,
            CheckDuplicate = true,
            IPAM = new NetworkIpam("default", [new NetworkIpamPool(subnet.ToString(), null)]),
            Options = new()
            {
                ["com.docker.network.bridge.inhibit_ipv4"] = "true",
                ["com.docker.network.bridge.enable_icc"] = "true",
            },
            Labels = naming.Labels("network", projectId),
        };

        CheckNetwork(body, projectId, subnet);
        return body;
    }

    public void CheckNetwork(NetworkCreateBody body, string projectId, IPNetwork subnet)
    {
        var pool = SubnetPool.Parse(Settings.Sandbox.SubnetPool);
        Require(body.Name == naming.Network(projectId), "network Name");
        Require(body.Driver == "bridge" && body.Internal && !body.Attachable && !body.EnableIPv6, "network Driver, Internal, Attachable, EnableIPv6");
        Require(body.IPAM is { Driver: "default", Config: [{ Gateway: null } only] } && only.Subnet == subnet.ToString()
                && subnet.PrefixLength == Settings.Sandbox.SubnetPrefix && pool.Contains(subnet.BaseAddress), "network IPAM");
        Require(body.Options is { Count: 2 } o && NetworkOptionKeys.All(k => o.GetValueOrDefault(k) == "true"), "network Options");
        Require(body.Labels is { Count: 3 } l && l.GetValueOrDefault(Naming.SandboxLabel) == "network"
                && l.GetValueOrDefault(Naming.InstanceLabel) == naming.Instance && l.GetValueOrDefault(Naming.ProjectLabel) == projectId,
            "network Labels");
    }

    private bool EnvIsSafe(List<string> env, ContainerPlan plan)
    {
        // Exactly the fixed variables, values included, then the function's own, none of them reserved or repeated.
        var fixedEnv = FixedEnv(plan);
        var own = plan.Env ?? new Dictionary<string, string>();
        if (env.Count != fixedEnv.Count + own.Count || !env.Take(fixedEnv.Count).SequenceEqual(fixedEnv, StringComparer.Ordinal))
        {
            return false;
        }

        var names = env.Select(e => e[..Math.Max(0, e.IndexOf('=', StringComparison.Ordinal))]).ToList();
        return names.Skip(fixedEnv.Count).All(n => n.Length > 0 && !SandboxEnv.IsReserved(n))
               && names.Distinct(StringComparer.Ordinal).Count() == names.Count;
    }

    private static bool IsPrivate(string? mode) => mode is null or "" or "private";

    private static void Require(bool ok, string field)
    {
        if (!ok)
        {
            throw Refuse(field);
        }
    }

    private static SandboxPolicyException Refuse(string field) => new(field);
}

/// <summary>A body that strayed from the hardened shape. Never expected; a bug, so it answers 500 and logs an error.</summary>
internal sealed class SandboxPolicyException(string field)
    : Exception($"The sandbox policy refused a container or network body: {field} is not the hardened value.")
{
    public string Field { get; } = field;
}
