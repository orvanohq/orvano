using System.Text.Json.Serialization;

namespace Orvano.Executor.Docker;

// The Docker Engine API shapes the executor sends and reads (API 1.44). Property names are Docker's own (PascalCase),
// so the context below uses no naming policy. Only the fields the executor uses are modeled; Docker ignores the rest.

internal sealed record DockerVersion(string? Version, string? ApiVersion, string? MinAPIVersion);

internal sealed record DockerInfo(Dictionary<string, DockerRuntime>? Runtimes, string? DefaultRuntime, List<List<string>>? DriverStatus = null);

internal sealed record DockerRuntime(string? Path);

internal sealed record ContainerCreateBody
{
    public string? Image { get; init; }
    public string? User { get; init; }
    public string? Hostname { get; init; }
    public string? WorkingDir { get; init; }
    public List<string>? Env { get; init; }
    public List<string>? Cmd { get; init; }
    public List<string>? Entrypoint { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public bool AttachStdin { get; init; }
    public bool AttachStdout { get; init; }
    public bool AttachStderr { get; init; }
    public bool Tty { get; init; }
    public bool OpenStdin { get; init; }
    public bool NetworkDisabled { get; init; }
    public HostConfig? HostConfig { get; init; }
    public NetworkingConfig? NetworkingConfig { get; init; }
}

internal sealed record HostConfig
{
    public bool Privileged { get; init; }
    public bool ReadonlyRootfs { get; init; }
    public Dictionary<string, string>? Tmpfs { get; init; }
    public List<string>? CapAdd { get; init; }
    public List<string>? CapDrop { get; init; }
    public List<string>? SecurityOpt { get; init; }
    public List<string>? Binds { get; init; }
    public List<DockerMount>? Mounts { get; init; }
    public List<DockerDevice>? Devices { get; init; }
    public List<string>? VolumesFrom { get; init; }
    public List<string>? Links { get; init; }
    public List<string>? ExtraHosts { get; init; }
    public List<string>? Dns { get; init; }
    public Dictionary<string, string>? Sysctls { get; init; }
    public Dictionary<string, List<PortBinding>>? PortBindings { get; init; }
    public bool PublishAllPorts { get; init; }
    public string? NetworkMode { get; init; }
    public string? PidMode { get; init; }
    public string? IpcMode { get; init; }
    public string? UTSMode { get; init; }
    public string? UsernsMode { get; init; }
    public string? CgroupnsMode { get; init; }
    public string? Runtime { get; init; }
    public bool? Init { get; init; }
    public long Memory { get; init; }
    public long MemorySwap { get; init; }
    public long NanoCpus { get; init; }
    public long? PidsLimit { get; init; }
    public List<DockerUlimit>? Ulimits { get; init; }
    public int OomScoreAdj { get; init; }
    public bool? OomKillDisable { get; init; }
    public RestartPolicy? RestartPolicy { get; init; }
    public bool AutoRemove { get; init; }
    public LogConfig? LogConfig { get; init; }
    public Dictionary<string, string>? StorageOpt { get; init; }
    public List<string>? GroupAdd { get; init; }
    public long ShmSize { get; init; }
}

internal sealed record DockerMount(string? Type, string? Source, string? Target, bool? ReadOnly);

internal sealed record DockerDevice(string? PathOnHost, string? PathInContainer, string? CgroupPermissions);

internal sealed record PortBinding(string? HostIp, string? HostPort);

internal sealed record DockerUlimit(string Name, long Soft, long Hard);

internal sealed record RestartPolicy(string Name);

internal sealed record LogConfig(string Type, Dictionary<string, string> Config);

internal sealed record NetworkingConfig(Dictionary<string, EndpointSettings> EndpointsConfig);

internal sealed record EndpointSettings
{
    public EndpointIpamConfig? IPAMConfig { get; init; }
    public string? IPAddress { get; init; }
    public string? NetworkID { get; init; }
}

internal sealed record EndpointIpamConfig(string? IPv4Address);

internal sealed record CreatedResponse(string Id, List<string>? Warnings);

internal sealed record ContainerInspect
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? Image { get; init; }
    public ContainerState? State { get; init; }
    public ContainerConfigView? Config { get; init; }
    public HostConfig? HostConfig { get; init; }
    public NetworkSettings? NetworkSettings { get; init; }
    public long? SizeRw { get; init; }
}

internal sealed record ContainerState(string? Status, bool Running, bool OOMKilled, long ExitCode, int Pid);

internal sealed record ContainerConfigView
{
    public string? User { get; init; }
    public List<string>? Env { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public string? Hostname { get; init; }
    public string? WorkingDir { get; init; }
    public List<string>? Cmd { get; init; }
}

internal sealed record NetworkSettings(Dictionary<string, EndpointSettings>? Networks);

internal sealed record ContainerSummary(string Id, List<string>? Names, Dictionary<string, string>? Labels, string? State);

internal sealed record WaitResponse(long StatusCode);

internal sealed record NetworkCreateBody
{
    public required string Name { get; init; }
    public string Driver { get; init; } = "bridge";
    public bool Internal { get; init; }
    public bool Attachable { get; init; }
    public bool EnableIPv6 { get; init; }
    public bool CheckDuplicate { get; init; } = true;
    public NetworkIpam? IPAM { get; init; }
    public Dictionary<string, string>? Options { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
}

internal sealed record NetworkIpam(string Driver, List<NetworkIpamPool> Config);

internal sealed record NetworkIpamPool(string? Subnet, string? Gateway);

internal sealed record NetworkSummary
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public bool Internal { get; init; }
    public NetworkIpam? IPAM { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public Dictionary<string, string>? Options { get; init; }
    public Dictionary<string, NetworkContainer>? Containers { get; init; }
}

internal sealed record NetworkContainer(string? Name, string? IPv4Address);

internal sealed record NetworkConnectBody(string Container, EndpointSettings? EndpointConfig);

internal sealed record NetworkDisconnectBody(string Container, bool Force);

internal sealed record ImageInspect
{
    public string? Id { get; init; }
    public ImageConfig? Config { get; init; }
}

internal sealed record ImageConfig
{
    public List<string>? Env { get; init; }
    public List<string>? Cmd { get; init; }
    public Dictionary<string, System.Text.Json.JsonElement>? Volumes { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
}

internal sealed record ImageSummary(string Id, List<string>? RepoTags, Dictionary<string, string>? Labels);

internal sealed record CommitBody
{
    public string? User { get; init; }
    public string? WorkingDir { get; init; }
    public List<string>? Env { get; init; }
    public List<string>? Cmd { get; init; }
    public List<string>? Entrypoint { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
}

internal sealed record DockerError([property: JsonPropertyName("message")] string? Message);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DockerVersion))]
[JsonSerializable(typeof(DockerInfo))]
[JsonSerializable(typeof(ContainerCreateBody))]
[JsonSerializable(typeof(CreatedResponse))]
[JsonSerializable(typeof(ContainerInspect))]
[JsonSerializable(typeof(List<ContainerSummary>))]
[JsonSerializable(typeof(WaitResponse))]
[JsonSerializable(typeof(NetworkCreateBody))]
[JsonSerializable(typeof(NetworkSummary))]
[JsonSerializable(typeof(List<NetworkSummary>))]
[JsonSerializable(typeof(NetworkConnectBody))]
[JsonSerializable(typeof(NetworkDisconnectBody))]
[JsonSerializable(typeof(ImageInspect))]
[JsonSerializable(typeof(List<ImageSummary>))]
[JsonSerializable(typeof(CommitBody))]
[JsonSerializable(typeof(DockerError))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
internal sealed partial class DockerJsonContext : JsonSerializerContext;
