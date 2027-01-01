using Orvano.Cli.Core;

namespace Orvano.Cli.Tests.Support;

/// <summary>
/// A scripted <c>docker</c> for the <c>orvano dev</c> tests (spec 0059): it records every run and answers like a
/// healthy Docker Desktop, keeping one stack's containers and volumes as state. <c>On</c> overrides an answer
/// for runs whose arguments contain a text.
/// </summary>
internal sealed class FakeDocker
{
    private readonly List<(string Contains, Func<ProcessRun, ProcessResult> Answer)> _overrides = [];

    public List<ProcessRun> Runs { get; } = [];

    /// <summary>Whether the stack has containers (made by <c>up</c>, removed by <c>down</c>).</summary>
    public bool Containers { get; set; }

    /// <summary>Whether the stack's containers run.</summary>
    public bool Running { get; set; }

    /// <summary>Whether the stack has volumes (made by <c>up</c>, removed by <c>down -v</c>).</summary>
    public bool Volumes { get; set; }

    public int CaddyPort { get; set; } = 7480;

    /// <summary>Health of every service while running.</summary>
    public string Health { get; set; } = "healthy";

    public string ServerOs { get; set; } = "linux";

    public string ComposeVersion { get; set; } = "2.35.1-desktop.1";

    public bool Installed { get; set; } = true;

    // ---- Spec 0089: the server stack (Compose project orvano) ----------------------------------------------------

    public string EngineVersion { get; set; } = "28.1.1";

    public string SecurityOptions { get; set; } = """["name=apparmor","name=seccomp,profile=builtin","name=cgroupns"]""";

    /// <summary>Whether Docker holds containers or volumes of the project orvano before the run (a removed folder's leftovers).</summary>
    public bool ServerLeftovers { get; set; }

    /// <summary>What Docker says to a network with IPv6; <see langword="null"/> when it makes it (spec 0101, AC-4).</summary>
    public string? Ipv6Error { get; set; }

    /// <summary>How the one shot service <c>caddy-volumes</c> ended.</summary>
    public int VolumesExitCode { get; set; }

    /// <summary>orvano's address on the edge network.</summary>
    public string OrvanoAddress { get; set; } = "172.18.0.5";

    /// <summary>The health of each server service, in turn per <c>ps</c>; the last one repeats.</summary>
    public Queue<Dictionary<string, (string State, string Health)>> ServerStates { get; } = [];

    private Dictionary<string, (string State, string Health)>? _serverState;

    private static readonly string[] ServerServices = ["caddy", "docker-guard", "docker-socket-proxy", "orvano", "orvano-executor", "postgres"];

    public bool ImagesPresent { get; set; } = true;

    /// <summary>The tag the server's orvano and orvano-executor containers run (spec 0095).</summary>
    public string ServerImageTag { get; set; } = "0.3.0";

    /// <summary>
    /// When the server's orvano container last stopped, as <c>docker inspect</c> says it; by default before any backup.
    /// A test moves it to say orvano ran again after one.
    /// </summary>
    public string OrvanoStoppedAt { get; set; } = "2026-01-01T00:00:00.123456789Z";

    /// <summary>When set, the server stack's <c>up</c> creates the containers but fails with this line.</summary>
    public string? UpError { get; set; }

    /// <summary>Lines <c>docker ps -aq --filter label=...</c> answers, the sandbox containers.</summary>
    public string SandboxContainers { get; set; } = "";

    /// <summary>Every run's arguments joined by spaces.</summary>
    public IEnumerable<string> Lines => Runs.Select(r => string.Join(' ', r.Arguments));

    public FakeDocker On(string contains, Func<ProcessRun, ProcessResult> answer)
    {
        _overrides.Insert(0, (contains, answer));
        return this;
    }

    public FakeDocker On(string contains, int exitCode, string output = "", string error = "") =>
        On(contains, _ => new ProcessResult(exitCode, output, error));

    public Task<ProcessResult> RunAsync(ProcessRun run, CancellationToken cancellationToken)
    {
        Runs.Add(run);
        var line = string.Join(' ', run.Arguments);
        if (!Installed)
        {
            return Task.FromResult(new ProcessResult(-1, "", "not found", Started: false));
        }

        foreach (var (contains, answer) in _overrides)
        {
            if (line.Contains(contains, StringComparison.Ordinal))
            {
                return Task.FromResult(Pass(run, answer(run)));
            }
        }

        return Task.FromResult(Pass(run, Default(line)));
    }

    // A passthrough run's output goes to its writer, as the real runner does.
    private static ProcessResult Pass(ProcessRun run, ProcessResult result)
    {
        if (run.OutputTo is { } output && result.Output.Length > 0)
        {
            output.Write(result.Output);
            result = result with { Output = "" };
        }

        if (run.ErrorTo is { } error && result.Error.Length > 0)
        {
            error.Write(result.Error);
            result = result with { Error = "" };
        }

        return result;
    }

    private ProcessResult Default(string line)
    {
        if (line.Contains("--project-name orvano ", StringComparison.Ordinal) || line.StartsWith("network ls", StringComparison.Ordinal)
            || line.StartsWith("inspect --format", StringComparison.Ordinal))
        {
            return Server(line);
        }

        if (line == "network create --internal --ipv6 orvano-ipv6-check" && Ipv6Error is { } refused)
        {
            return new ProcessResult(1, "", refused + "\n");
        }

        if (line == "version --format {{.Server.Version}}")
        {
            return Ok(EngineVersion + "\n");
        }

        if (line == "info --format {{json .SecurityOptions}}")
        {
            return Ok(SecurityOptions + "\n");
        }

        if (line.StartsWith("ps --all --quiet --filter label=com.docker.compose.project=orvano", StringComparison.Ordinal)
            || line.StartsWith("volume ls --quiet --filter label=com.docker.compose.project=orvano", StringComparison.Ordinal))
        {
            return Ok(ServerLeftovers ? "leftover\n" : "");
        }

        if (line.StartsWith("version", StringComparison.Ordinal))
        {
            return Ok(ServerOs + "\n");
        }

        if (line == "compose version --short")
        {
            return Ok(ComposeVersion + "\n");
        }

        if (line.StartsWith("image inspect", StringComparison.Ordinal))
        {
            return ImagesPresent ? Ok("sha256:1\nsha256:2\n") : new ProcessResult(1, "", "Error: No such image");
        }

        if (line.StartsWith("volume ls", StringComparison.Ordinal))
        {
            return Ok(Volumes ? "orvano-dev-default_postgres-data\n" : "");
        }

        if (line.EndsWith("ps --all -q", StringComparison.Ordinal))
        {
            return Ok(Containers ? "c1\nc2\n" : "");
        }

        if (line.EndsWith("ps --all --format json", StringComparison.Ordinal))
        {
            return Ok(Containers ? Services() : "");
        }

        if (line.Contains(" up -d --wait", StringComparison.Ordinal))
        {
            Containers = Running = Volumes = true;
            return new ProcessResult(0, "", " Container orvano-dev-default-orvano-1  Healthy\n");
        }

        if (line.Contains(" down", StringComparison.Ordinal))
        {
            Containers = Running = false;
            if (line.Contains(" -v", StringComparison.Ordinal))
            {
                Volumes = false;
            }

            return Ok("");
        }

        if (line.StartsWith("ps -aq", StringComparison.Ordinal))
        {
            return Ok(SandboxContainers);
        }

        return Ok("");
    }

    private ProcessResult Server(string line)
    {
        if (line.EndsWith(" up --detach --remove-orphans", StringComparison.Ordinal))
        {
            Containers = Running = Volumes = true;
            return UpError is { } error
                ? new ProcessResult(1, "", $" Container orvano-orvano-1  Started\n{error}\n")
                : new ProcessResult(0, "", " Container orvano-orvano-1  Started\n");
        }

        if (line.EndsWith(" ps --all --format json", StringComparison.Ordinal))
        {
            if (!Containers)
            {
                return Ok("");
            }

            if (ServerStates.TryDequeue(out var next))
            {
                _serverState = next;
            }

            var lines = ServerServices
                .Select(name => _serverState is { } states && states.TryGetValue(name, out var s) ? (name, s.State, s.Health)
                    : name == "orvano" && !Running ? (name, State: "exited", Health: "") : (name, State: "running", Health: Health))
                .Where(service => service.State != "missing")
                .Select(service => $$"""{"Name":"orvano-{{service.name}}-1","Service":"{{service.name}}","State":"{{service.State}}","Health":"{{service.Health}}","Image":"{{ServerImage(service.name)}}","RunningFor":"2 days ago","Publishers":[]}""")
                // The one shot service ends before caddy starts, and stays in the list as exited (spec 0101, AC-13).
                .Append($$"""{"Name":"orvano-caddy-volumes-1","Service":"caddy-volumes","State":"exited","Health":"","ExitCode":{{VolumesExitCode}},"Image":"{{ServerImage("caddy")}}","RunningFor":"2 days ago","Publishers":[]}""");
            return Ok(string.Join('\n', lines) + "\n");
        }

        if (line.EndsWith(" stop orvano", StringComparison.Ordinal))
        {
            Running = false;
            return new ProcessResult(0, "", " Container orvano-orvano-1  Stopped\n");
        }

        if (line.EndsWith(" ps --all --quiet orvano", StringComparison.Ordinal))
        {
            return Ok(Containers ? "c0ffee0123\n" : "");
        }

        if (line.StartsWith("inspect --format", StringComparison.Ordinal) && line.Contains(".State.FinishedAt", StringComparison.Ordinal))
        {
            return Ok($"False {(Running ? "true" : "false")} {OrvanoStoppedAt}\n");
        }

        if (line.EndsWith(" ps --quiet orvano", StringComparison.Ordinal))
        {
            return Ok(Running ? "c0ffee0123\n" : "");
        }

        if (line.StartsWith("network ls", StringComparison.Ordinal))
        {
            return Ok(Containers ? "orvano_edge\n" : "");
        }

        if (line.StartsWith("inspect --format", StringComparison.Ordinal))
        {
            return Ok(OrvanoAddress + "\n");
        }

        return Ok("");
    }

    private string ServerImage(string service) => service switch
    {
        "orvano" => $"ghcr.io/orvanohq/orvano:{ServerImageTag}",
        "orvano-executor" or "docker-guard" => $"ghcr.io/orvanohq/orvano-executor:{ServerImageTag}",
        "postgres" => "postgres:17",
        "caddy" => "caddy:2",
        _ => "tecnativa/docker-socket-proxy:0.3",
    };

    private string Services()
    {
        var state = Running ? "running" : "exited";
        var health = Running ? Health : "";
        string Service(string name, string ports = "[]") =>
            $$"""{"Name":"orvano-dev-default-{{name}}-1","Service":"{{name}}","State":"{{state}}","Health":"{{health}}","Publishers":{{ports}}}""";
        var caddyPorts = Running ? $$"""[{"URL":"127.0.0.1","TargetPort":80,"PublishedPort":{{CaddyPort}},"Protocol":"tcp"}]""" : "[]";
        return string.Join('\n', Service("caddy", caddyPorts), """{"Name":"orvano-dev-default-caddy-volumes-1","Service":"caddy-volumes","State":"exited","Health":"","ExitCode":0,"Publishers":[]}""", Service("mailpit"), Service("orvano"), Service("orvano-executor"), Service("postgres")) + "\n";
    }

    private static ProcessResult Ok(string output) => new(0, output, "");
}
