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

    public bool ImagesPresent { get; set; } = true;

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

    private string Services()
    {
        var state = Running ? "running" : "exited";
        var health = Running ? Health : "";
        string Service(string name, string ports = "[]") =>
            $$"""{"Name":"orvano-dev-default-{{name}}-1","Service":"{{name}}","State":"{{state}}","Health":"{{health}}","Publishers":{{ports}}}""";
        var caddyPorts = Running ? $$"""[{"URL":"127.0.0.1","TargetPort":80,"PublishedPort":{{CaddyPort}},"Protocol":"tcp"}]""" : "[]";
        return string.Join('\n', Service("caddy", caddyPorts), Service("mailpit"), Service("orvano"), Service("orvano-executor"), Service("postgres")) + "\n";
    }

    private static ProcessResult Ok(string output) => new(0, output, "");
}
