using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Support;

/// <summary>
/// The Docker world of the executor's suites (spec 0053, AC-8): the socket proxy with the flags from
/// <c>deploy/compose.yaml</c>, <c>docker-guard</c> in front of it (spec 0101), the real executor (its build output mounted into the image's own base), Postgres, a stand
/// in for <c>orvano</c>, an egress target the test process serves at the host gateway, and the probe function built
/// once. One per test run (<see cref="SandboxSuite"/>); everything it and the executor made is removed at the end.
/// </summary>
public sealed class SandboxEnvironment : IAsyncLifetime
{
    public const string Instance = "test";
    public const string SubnetPool = "10.214.0.0/16";
    public const string BaseImage = "node:22-alpine";
    public const string ProxyImage = "wollomatic/socket-proxy:1.14.0";
    public const string ExecutorBaseImage = "mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra";

    /// <summary>The host name the egress allowlist names; the executor and control containers map it to the host gateway.</summary>
    public const string AllowedHost = "host.docker.internal";

    /// <summary>A name on the run allowlist that the executor resolves to a private address, which the proxy must refuse.</summary>
    public const string PrivateHost = "private.test";

    public const string PrivateHostAddress = "10.255.255.1";

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<IContainer> _containers = [];
    private readonly List<INetwork> _networks = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _listenerStop;

    /// <summary>The executor token, also what a test plants to check it never reaches a log.</summary>
    public string Token { get; } = "tok_" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    public string Runtime { get; } = Environment.GetEnvironmentVariable("ORVANO_TEST_SANDBOX_RUNTIME") is { Length: > 0 } runtime ? runtime : "runc";

    public INetwork DockerNetwork { get; private set; } = null!;

    /// <summary>What only docker-guard and the socket proxy share (spec 0101).</summary>
    public INetwork SocketNetwork { get; private set; } = null!;

    public INetwork ExecutorNetwork { get; private set; } = null!;

    public INetwork DataNetwork { get; private set; } = null!;

    public INetwork EgressNetwork { get; private set; } = null!;

    public IContainer Proxy { get; private set; } = null!;

    public IContainer Guard { get; private set; } = null!;

    public IContainer Executor { get; private set; } = null!;

    public IContainer Postgres { get; private set; } = null!;

    public IContainer OrvanoStandIn { get; private set; } = null!;

    /// <summary>The host gateway address as containers see it (<c>host-gateway</c>).</summary>
    public string GatewayAddress { get; private set; } = "";

    /// <summary>The port of the test process's egress target.</summary>
    public int ListenerPort { get; private set; }

    /// <summary>How many requests the egress target answered.</summary>
    public int ListenerHits => _listenerHits;

    private int _listenerHits;

    /// <summary>The request heads the egress target received, the API route's upstream too (spec 0062, AC-16).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> ListenerHeads { get; } = new();

    public Uri ExecutorUrl { get; private set; } = null!;

    /// <summary>The probe image built by the executor, shared by every test that does not need its own.</summary>
    public string ProbeImageId { get; private set; } = "";

    public string ProbeProjectId { get; } = ProjectId.New().ToString();

    public IReadOnlyList<string> ProxyFlags { get; private set; } = [];

    public static string RepoRoot { get; } = FindRepoRoot();

    public async ValueTask InitializeAsync()
    {
        await RemoveLeftoversAsync();

        ProxyFlags = ReadProxyFlags(Path.Combine(RepoRoot, "deploy", "compose.yaml"));
        StartListener();

        DockerNetwork = await NetworkAsync("docker", @internal: true);
        SocketNetwork = await NetworkAsync("docker-socket", @internal: true);
        ExecutorNetwork = await NetworkAsync("executor", @internal: true);
        DataNetwork = await NetworkAsync("data", @internal: true);
        EgressNetwork = await NetworkAsync("egress", @internal: false);

        GatewayAddress = await FindGatewayAsync();

        // On an internal network nothing is published, so readiness comes from inside the container.
        Postgres = new ContainerBuilder("postgres:17")
            .WithName($"orvano-test-postgres-{_suffix}")
            .WithNetwork(DataNetwork)
            .WithNetworkAliases("postgres")
            .WithEnvironment("POSTGRES_PASSWORD", "sandbox-test")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", "postgres"))
            .Build();
        _containers.Add(Postgres);
        await Postgres.StartAsync();

        OrvanoStandIn = new ContainerBuilder(BaseImage)
            .WithName($"orvano-test-standin-{_suffix}")
            .WithNetwork(ExecutorNetwork)
            .WithNetworkAliases("orvano")
            .WithCommand("node", "-e", "require('http').createServer((q,s)=>s.end('orvano')).listen(8080)")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8080))
            .Build();
        _containers.Add(OrvanoStandIn);
        await OrvanoStandIn.StartAsync();

        // The guard first: the executor asks Docker as soon as it starts.
        Guard = new ContainerBuilder(ExecutorBaseImage)
            .WithName($"orvano-test-guard-{_suffix}")
            .WithNetwork(DockerNetwork)
            .WithNetwork(SocketNetwork)
            .WithNetworkAliases("docker-guard")
            .WithBindMount(ExecutorBinaries(), "/app", AccessMode.ReadOnly)
            .WithWorkingDirectory("/app")
            .WithEntrypoint("dotnet", "/app/Orvano.Executor.dll", "docker-guard")
            .WithTmpfsMount("/tmp")
            .WithEnvironment("Guard__Runtime", Runtime)
            .WithEnvironment("Guard__BaseImages", BaseImage)
            .WithCreateParameterModifier(create =>
            {
                create.HostConfig ??= new HostConfig();
                create.HostConfig.ReadonlyRootfs = true;
                create.HostConfig.CapDrop = ["ALL"];
                create.HostConfig.SecurityOpt = ["no-new-privileges:true"];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("dotnet", "/app/Orvano.Executor.dll", "docker-guard", "healthcheck"))
            .Build();
        _containers.Add(Guard);
        await Guard.StartAsync();

        Executor = new ContainerBuilder(ExecutorBaseImage)
            .WithName($"orvano-test-executor-{_suffix}")
            .WithNetwork(DockerNetwork)
            .WithNetwork(ExecutorNetwork)
            .WithNetwork(EgressNetwork)
            .WithNetworkAliases("orvano-executor")
            .WithExtraHost(AllowedHost, "host-gateway")
            .WithExtraHost(PrivateHost, PrivateHostAddress)
            .WithBindMount(ExecutorBinaries(), "/app", AccessMode.ReadOnly)
            .WithWorkingDirectory("/app")
            .WithEntrypoint("dotnet", "/app/Orvano.Executor.dll")
            .WithTmpfsMount("/tmp")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithEnvironment(ExecutorEnvironment())
            .WithCreateParameterModifier(create =>
            {
                create.HostConfig ??= new HostConfig();
                create.HostConfig.ReadonlyRootfs = true;
                create.HostConfig.CapDrop = ["ALL"];
                create.HostConfig.SecurityOpt = ["no-new-privileges:true"];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/healthz")))
            .Build();
        _containers.Add(Executor);
        await Executor.StartAsync();
        ExecutorUrl = new Uri($"http://{Executor.Hostname}:{Executor.GetMappedPublicPort(8080)}");

        Proxy = new ContainerBuilder(ProxyImage)
            .WithName($"orvano-test-proxy-{_suffix}")
            .WithNetwork(SocketNetwork)
            .WithNetworkAliases("docker-socket-proxy")
            .WithBindMount("/var/run/docker.sock", "/var/run/docker.sock", AccessMode.ReadOnly)
            .WithCommand([.. ProxyFlags])
            .WithCreateParameterModifier(create =>
            {
                create.User = "0:0";
                create.HostConfig ??= new HostConfig();
                create.HostConfig.ReadonlyRootfs = true;
                create.HostConfig.CapDrop = ["ALL"];
                create.HostConfig.SecurityOpt = ["no-new-privileges:true"];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("socket-proxy running"))
            .Build();
        _containers.Add(Proxy);
        await Proxy.StartAsync();

        await WaitReadyAsync();
        ProbeImageId = await BuildProbeAsync(ProbeProjectId, "probe");
    }

    public async ValueTask DisposeAsync()
    {
        if (Executor is not null)
        {
            // The executor's whole log, for a failed run: bin/<config>/net10.0/executor.log.
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "executor.log"), await ExecutorLogsAsync());
        }

        if (Guard is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "docker-guard.log"), await GuardLogsAsync());
        }

        _listenerStop?.Cancel();
        _listener?.Stop();
        _listenerStop?.Dispose();
        foreach (var container in Enumerable.Reverse(_containers))
        {
            await container.DisposeAsync();
        }

        await RemoveLeftoversAsync();

        foreach (var network in _networks)
        {
            await network.DisposeAsync();
        }
    }

    /// <summary>
    /// Starts a second executor beside the first, with its own instance, pool and settings, reaching Docker through the
    /// same <c>docker-guard</c> (it carries the guard's allowed name too). The caller disposes it.
    /// </summary>
    public async Task<IContainer> StartExtraExecutorAsync(string instance, string pool, IReadOnlyDictionary<string, string> settings,
        bool waitReady = true)
    {
        var env = ExecutorEnvironment();
        env["Executor__Sandbox__Instance"] = instance;
        env["Executor__Sandbox__SubnetPool"] = pool;
        foreach (var (name, value) in settings)
        {
            env[name] = value;
        }

        var executor = new ContainerBuilder(ExecutorBaseImage)
            .WithName($"orvano-test-executor-{instance}-{_suffix}")
            .WithNetwork(DockerNetwork)
            .WithNetwork(EgressNetwork)
            .WithNetworkAliases("orvano-executor")
            .WithExtraHost(AllowedHost, "host-gateway")
            .WithBindMount(ExecutorBinaries(), "/app", AccessMode.ReadOnly)
            .WithWorkingDirectory("/app")
            .WithEntrypoint("dotnet", "/app/Orvano.Executor.dll")
            .WithTmpfsMount("/tmp")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithEnvironment(env)
            .WithCreateParameterModifier(create =>
            {
                create.HostConfig ??= new HostConfig();
                create.HostConfig.ReadonlyRootfs = true;
                create.HostConfig.CapDrop = ["ALL"];
                create.HostConfig.SecurityOpt = ["no-new-privileges:true"];
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/healthz")))
            .Build();
        await executor.StartAsync();
        if (waitReady)
        {
            await WaitReadyAsync(ClientFor(executor), executor);
        }

        return executor;
    }

    /// <summary>A client for another executor container.</summary>
    internal ExecutorClient ClientFor(IContainer executor)
    {
        var http = new HttpClient(ExecutorClient.Handler());
        var options = new ExecutorOptions { BaseUrl = $"http://{executor.Hostname}:{executor.GetMappedPublicPort(8080)}/", Token = Token };
        ExecutorClient.Configure(http, options);
        return new ExecutorClient(http, Options.Create(options));
    }

    /// <summary>A client like orvano's, with the token.</summary>
    internal ExecutorClient Client(string? token = null)
    {
        var http = new HttpClient(ExecutorClient.Handler());
        var options = new ExecutorOptions { BaseUrl = ExecutorUrl.ToString(), Token = token ?? Token };
        ExecutorClient.Configure(http, options);
        return new ExecutorClient(http, Options.Create(options));
    }

    /// <summary>A raw HTTP client on the executor's port, with no token.</summary>
    public HttpClient RawClient() => new() { BaseAddress = ExecutorUrl, Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Builds the probe for a project and answers its image ID.</summary>
    public async Task<string> BuildProbeAsync(string projectId, string buildId)
    {
        using var source = ProbeSource();
        var result = await Client().BuildAsync(
            new SandboxBuildRequest(projectId, buildId, BaseImage, ["sh", "-c", "echo building probe && ls /workspace"], ["node", "/workspace/server.js"], null),
            source, onLog: null, CancellationToken.None);
        return result is { Status: "succeeded", ImageId: { } image }
            ? image
            : throw new InvalidOperationException($"The probe build failed: {result.Reason} {result.ExitCode}");
    }

    /// <summary>The probe's source as a plain tar with one file.</summary>
    public static MemoryStream ProbeSource()
    {
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "server.js")
            {
                DataStream = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Probe", "server.js"))),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            };
            writer.WriteEntry(entry);
        }

        output.Position = 0;
        return output;
    }

    /// <summary>
    /// Runs a short lived control container outside the sandbox and answers its exit code and output. It proves a
    /// target is live, so a failure from inside the sandbox means the wall, not a dead target.
    /// </summary>
    public static Task<(long ExitCode, string Output)> RunControlAsync(INetwork? network, params string[] command) =>
        RunControlAsync(network, alias: null, env: null, command);

    /// <summary>A control container with a network alias (to stand where a named service stands) and variables.</summary>
    public static async Task<(long ExitCode, string Output)> RunControlAsync(INetwork? network, string? alias,
        IReadOnlyDictionary<string, string>? env, params string[] command)
    {
        var builder = new ContainerBuilder(BaseImage)
            .WithExtraHost(AllowedHost, "host-gateway")
            .WithEntrypoint(command)
            .WithWaitStrategy(Wait.ForUnixContainer());
        if (network is not null)
        {
            builder = builder.WithNetwork(network);
        }

        if (alias is not null)
        {
            builder = builder.WithNetworkAliases(alias);
        }

        foreach (var (name, value) in env ?? new Dictionary<string, string>())
        {
            builder = builder.WithEnvironment(name, value);
        }

        await using var container = builder.Build();
        await container.StartAsync();
        var exit = await container.GetExitCodeAsync();
        var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: false);
        return (exit, stdout + stderr);
    }

    /// <summary>A container's address on one network.</summary>
    public static async Task<string> AddressOnAsync(IContainer container, INetwork network) =>
        (await DockerCli.InspectAsync(container.Id)).GetProperty("NetworkSettings").GetProperty("Networks")
        .GetProperty(network.Name).GetProperty("IPAddress").GetString()!;

    /// <summary>The gateway address of one network, or null when Docker gave it none.</summary>
    public static async Task<string?> GatewayOfAsync(INetwork network)
    {
        var config = (await DockerCli.InspectAsync("--type", "network", network.Name)).GetProperty("IPAM").GetProperty("Config");
        return config.EnumerateArray().Select(c => c.TryGetProperty("Gateway", out var g) ? g.GetString() : null).FirstOrDefault(g => !string.IsNullOrEmpty(g));
    }

    /// <summary>Everything the executor has logged so far.</summary>
    public async Task<string> ExecutorLogsAsync()
    {
        var (stdout, stderr) = await Executor.GetLogsAsync(timestampsEnabled: false);
        return stdout + stderr;
    }

    /// <summary>Everything docker-guard has logged so far.</summary>
    public async Task<string> GuardLogsAsync()
    {
        var (stdout, stderr) = await Guard.GetLogsAsync(timestampsEnabled: false);
        return stdout + stderr;
    }

    private async Task<INetwork> NetworkAsync(string name, bool @internal)
    {
        var network = new NetworkBuilder()
            .WithName($"orvano-test-{name}-{_suffix}")
            .WithCreateParameterModifier(create => create.Internal = @internal)
            .Build();
        await network.CreateAsync();
        _networks.Add(network);
        return network;
    }

    private Dictionary<string, string> ExecutorEnvironment() => new(StringComparer.Ordinal)
    {
        ["Executor__Token"] = Token,
        ["Executor__Docker__Url"] = "http://docker-guard:2375",
        ["Executor__Sandbox__Instance"] = Instance,
        ["Executor__Sandbox__SubnetPool"] = SubnetPool,
        ["Executor__Sandbox__Runtime"] = Runtime,
        ["Executor__Builds__BaseImages"] = BaseImage,
        ["Executor__Egress__RunHosts"] = $"{AllowedHost},{PrivateHost}",
        ["Executor__Egress__BuildHosts"] = AllowedHost,
        ["Executor__Egress__Ports"] = $"80,443,{ListenerPort}",
        ["Executor__Egress__AllowPrivate"] = $"{GatewayAddress}/32",
        // The API route (spec 0062, AC-16) goes to the test's own listener, which records each request head.
        ["Executor__Egress__ApiUpstream"] = $"http://{AllowedHost}:{ListenerPort}",
        ["Logging__LogLevel__Default"] = "Information",
    };

    private static async Task<string> FindGatewayAsync()
    {
        var (exit, output) = await RunControlAsync(null, "sh", "-c", $"getent hosts {AllowedHost} | cut -d' ' -f1");
        var address = output.Trim().Split('\n')[0].Trim();
        return exit == 0 && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? address
            : throw new InvalidOperationException($"Could not find the host gateway address: {output}");
    }

    private Task WaitReadyAsync() => WaitReadyAsync(Client(), Executor);

    private static async Task WaitReadyAsync(ExecutorClient client, IContainer executor)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        SandboxStatus? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                last = await client.GetStatusAsync(CancellationToken.None);
                if (last.Ready)
                {
                    return;
                }
            }
            catch (Exception e) when (e is ExecutorUnavailableException or ExecutorProblemException or HttpRequestException)
            {
                // Still starting.
            }

            await Task.Delay(500);
        }

        var (stdout, stderr) = await executor.GetLogsAsync(timestampsEnabled: false);
        throw new InvalidOperationException($"The executor never became ready: {last}{Environment.NewLine}{stdout}{stderr}");
    }

    /// <summary>Serves the egress target: one fixed answer per connection, CONNECT tunnels included (they carry plain HTTP).</summary>
    private void StartListener()
    {
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        ListenerPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _listenerStop = new CancellationTokenSource();
        var stop = _listenerStop.Token;
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(stop);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[16384];
                            var read = 0;
                            while (read < buffer.Length && !Encoding.Latin1.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                            {
                                var n = await stream.ReadAsync(buffer.AsMemory(read), stop);
                                if (n == 0)
                                {
                                    return;
                                }

                                read += n;
                            }

                            Interlocked.Increment(ref _listenerHits);
                            ListenerHeads.Enqueue(Encoding.Latin1.GetString(buffer, 0, read));
                            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 9\r\nConnection: close\r\n\r\negress-ok"u8.ToArray(), stop);
                        }
                        catch (Exception)
                        {
                            // A test closed early.
                        }
                    }
                }, stop);
            }
        }, stop);
    }

    /// <summary>Removes every container, network and image of this test instance, from this run or an earlier one.</summary>
    private static async Task RemoveLeftoversAsync()
    {
        foreach (var instance in new[] { Instance, ExtraInstance, NoRuntimeInstance, OtherInstance })
        {
            await RemoveLeftoversAsync(instance);
        }
    }

    /// <summary>The instances the second executors of the cleanup and runtime suites use, and one no executor owns.</summary>
    public const string ExtraInstance = "extra";

    public const string NoRuntimeInstance = "norun";

    public const string OtherInstance = "other";

    /// <summary>Removes every container, network and image labeled with one instance.</summary>
    public static async Task RemoveLeftoversAsync(string instance)
    {
        var label = $"label=orvano.instance={instance}";
        foreach (var container in await DockerCli.ListAsync("container", label))
        {
            await DockerCli.RunAsync("rm", "-f", "-v", container);
        }

        foreach (var network in await DockerCli.ListAsync("network", label))
        {
            var members = await DockerCli.OutputAsync("network", "inspect", "-f", "{{range $k, $v := .Containers}}{{println $k}}{{end}}", network);
            foreach (var member in members.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                await DockerCli.RunAsync("network", "disconnect", "-f", network, member);
            }

            await DockerCli.RunAsync("network", "rm", network);
        }

        foreach (var image in await DockerCli.ListAsync("image", label))
        {
            await DockerCli.RunAsync("rmi", "-f", image);
        }
    }

    /// <summary>The socket proxy's flags as deploy/compose.yaml lists them under its command.</summary>
    public static IReadOnlyList<string> ReadProxyFlags(string composePath)
    {
        var flags = new List<string>();
        var inService = false;
        var inCommand = false;
        foreach (var line in File.ReadLines(composePath))
        {
            if (line.StartsWith("  docker-socket-proxy:", StringComparison.Ordinal))
            {
                inService = true;
                continue;
            }

            if (!inService)
            {
                continue;
            }

            if (line.Length > 2 && line[0] == ' ' && line[2] != ' ')
            {
                break;
            }

            if (line.Trim() == "command:")
            {
                inCommand = true;
                continue;
            }

            if (inCommand)
            {
                var item = line.Trim();
                if (!item.StartsWith("- '", StringComparison.Ordinal) || !item.EndsWith('\''))
                {
                    break;
                }

                flags.Add(item[3..^1]);
            }
        }

        return flags.Count > 0 ? flags : throw new InvalidOperationException("deploy/compose.yaml lists no docker-socket-proxy flags.");
    }

    internal static string ExecutorBinaries()
    {
        var configuration = typeof(SandboxEnvironment).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "Debug";
        var folder = Path.Combine(RepoRoot, "server", "src", "Orvano.Executor", "bin", configuration, "net10.0");
        return File.Exists(Path.Combine(folder, "Orvano.Executor.dll"))
            ? folder
            : throw new InvalidOperationException($"No executor build at {folder}. Build the solution first.");
    }

    private static string FindRepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("Could not find the repo root (Orvano.slnx).");
    }
}

/// <summary>Every Docker suite shares one <see cref="SandboxEnvironment"/> and runs one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class SandboxSuite : ICollectionFixture<SandboxEnvironment>
{
    public const string Name = "sandbox";
}
