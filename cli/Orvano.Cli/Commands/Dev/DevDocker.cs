using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Dev;

/// <summary>One service as <c>docker compose ps --format json</c> reports it.</summary>
internal sealed record ComposeService(string Service, string State, string? Health, IReadOnlyList<int> PublishedPorts, string? Image = null, string? RunningFor = null, int? ExitCode = null)
{
    public bool Running => State == "running";

    public bool Healthy => Running && Health is null or "" or "healthy";
}

/// <summary>
/// The one builder of every <c>docker</c> argument list the dev commands run (spec 0059, build plan step 2), and the
/// checks of AC-2. Every run is an argument list, never a shell, with the scrubbed environment of AC-2a.
/// </summary>
internal sealed class DevDocker(CliHost host, DevStack stack)
{
    public const string File = DockerChecks.File;

    /// <summary>The service of <c>compose.yaml</c> that gives Caddy its volumes and ends (spec 0101, AC-13).</summary>
    public const string OneShot = "caddy-volumes";

    /// <summary>The oldest Compose that reads <c>!override</c> (AC-2).</summary>
    public static Version MinimumCompose => DockerChecks.MinimumCompose;

    /// <summary>The scrubbed environment of AC-2a, shared with <c>orvano server init</c> (<see cref="DockerChecks.KeepVariable"/>).</summary>
    public static bool KeepVariable(string name) => DockerChecks.KeepVariable(name);

    /// <summary><c>docker compose</c> with this stack's project, its files and its <c>.env</c>.</summary>
    public IReadOnlyList<string> Compose(params IEnumerable<string> rest) =>
    [
        "compose", "-p", stack.Project,
        "-f", Path.Combine(stack.Folder, DevStack.ComposeFile),
        "-f", Path.Combine(stack.Folder, DevStack.DevComposeFile),
        "--env-file", stack.EnvPath,
        .. rest,
    ];

    /// <summary><c>docker compose</c> by project name only, which works with a damaged or missing state folder.</summary>
    public IReadOnlyList<string> ComposeByName(params IEnumerable<string> rest) => ["compose", "-p", stack.Project, .. rest];

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, TextWriter? errorTo = null, TextWriter? outputTo = null) =>
        host.RunProcess(new ProcessRun(File, arguments, errorTo, outputTo, KeepVariable), cancellationToken);

    /// <summary>The command line as a person would type it, for a dry run's plan.</summary>
    public static string Show(IReadOnlyList<string> arguments) =>
        string.Join(' ', new[] { File }.Concat(arguments.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a)));

    // ---- AC-2: Docker runs Linux containers, and Compose is new enough ------------------------------------------

    public Task CheckAsync(CancellationToken cancellationToken) => DockerChecks.CheckAsync(host, "orvano dev", server: false, cancellationToken);

    /// <summary>A Compose version such as <c>2.35.1</c>, <c>v2.24.4</c> or <c>2.35.1-desktop.1</c>; anything else is null.</summary>
    public static Version? ParseVersion(string text) => DockerChecks.ParseVersion(text);

    // ---- What Docker holds for this stack -----------------------------------------------------------------------

    /// <summary>Every service of the project, by project name; an unreadable answer is <c>cli.docker_unavailable</c>.</summary>
    public async Task<IReadOnlyList<ComposeService>> ServicesAsync(CancellationToken cancellationToken)
    {
        var ps = await RunAsync(ComposeByName("ps", "--all", "--format", "json"), cancellationToken).ConfigureAwait(false);
        if (!ps.Succeeded)
        {
            throw CliErrors.DockerUnavailable($"docker compose ps failed: {FirstLine(ps.Error) ?? "no reason given"}.");
        }

        return ParseServices(ps.Output);
    }

    /// <summary>
    /// Reads <c>ps --format json</c> both as one JSON array and as one object per line (AC-16). The one shot service
    /// <see cref="OneShot"/> is left out once it ended well (spec 0101): it has done its work and never runs on.
    /// </summary>
    public static IReadOnlyList<ComposeService> ParseServices(string output)
    {
        var text = output.Trim();
        if (text.Length == 0)
        {
            return [];
        }

        var services = new List<ComposeService>();
        try
        {
            if (text.StartsWith('['))
            {
                using var array = JsonDocument.Parse(text);
                services.AddRange(array.RootElement.EnumerateArray().Select(Service));
            }
            else
            {
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    using var one = JsonDocument.Parse(line);
                    services.Add(Service(one.RootElement));
                }
            }
        }
        catch (JsonException)
        {
            throw CliErrors.DockerUnavailable("docker compose ps answered something that is not JSON.");
        }

        return [.. services.Where(s => s is not { Service: OneShot, State: "exited", ExitCode: 0 }).OrderBy(s => s.Service, StringComparer.Ordinal)];
    }

    private static ComposeService Service(JsonElement element)
    {
        var ports = new List<int>();
        if (element.TryGetProperty("Publishers", out var publishers) && publishers.ValueKind == JsonValueKind.Array)
        {
            foreach (var publisher in publishers.EnumerateArray())
            {
                if (publisher.TryGetProperty("PublishedPort", out var port) && port.TryGetInt32(out var number) && number > 0)
                {
                    ports.Add(number);
                }
            }
        }

        return new ComposeService(Text(element, "Service") ?? Text(element, "Name") ?? "unknown", Text(element, "State") ?? "unknown", Text(element, "Health"), ports,
            Text(element, "Image"), Text(element, "RunningFor"),
            element.TryGetProperty("ExitCode", out var code) && code.TryGetInt32(out var exit) ? exit : null);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Whether Docker holds any container or volume of this stack's Compose project.</summary>
    public async Task<bool> ProjectExistsAsync(CancellationToken cancellationToken)
    {
        var containers = await RunAsync(ComposeByName("ps", "--all", "-q"), cancellationToken).ConfigureAwait(false);
        if (containers.Succeeded && containers.Output.Trim().Length > 0)
        {
            return true;
        }

        return (await VolumesAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    public async Task<IReadOnlyList<string>> VolumesAsync(CancellationToken cancellationToken)
    {
        return await ListAsync(["volume", "ls", "-q", "--filter", $"label=com.docker.compose.project={stack.Project}"], cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<string>> ListAsync(IReadOnlyList<string> command, CancellationToken cancellationToken)
    {
        var run = await RunAsync(command, cancellationToken).ConfigureAwait(false);
        return run.Succeeded ? Lines(run.Output)
            : throw CliErrors.DockerUnavailable($"docker {string.Join(' ', command.TakeWhile(a => !a.StartsWith('-')))} failed: {FirstLine(run.Error) ?? "no reason given"}.");
    }

    /// <summary>The networks of this stack's Compose project.</summary>
    public Task<IReadOnlyList<string>> NetworksAsync(CancellationToken cancellationToken) =>
        ListAsync(["network", "ls", "-q", "--filter", $"label=com.docker.compose.project={stack.Project}"], cancellationToken);

    /// <summary>
    /// Removes what <paramref name="list"/> lists. Answers what Docker kept and why, or <see langword="null"/> when nothing
    /// is left: an object that went on its own meanwhile is no failure.
    /// </summary>
    public async Task<string?> RemoveAsync(string what, IReadOnlyList<string> remove, Func<CancellationToken, Task<IReadOnlyList<string>>> list, CancellationToken cancellationToken)
    {
        var found = await list(cancellationToken).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return null;
        }

        var run = await RunAsync([.. remove, .. found.Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        if (run.Succeeded)
        {
            return null;
        }

        var left = await list(cancellationToken).ConfigureAwait(false);
        return left.Count == 0 ? null : $"the {what} {string.Join(", ", left.Distinct(StringComparer.Ordinal))}{(LastLine(run.Error) is { } line ? $" ({line})" : "")}";
    }

    /// <summary>Whether this stack's caddy already publishes <paramref name="port"/> (so a busy port is its own).</summary>
    public async Task<bool> HoldsPortAsync(int port, CancellationToken cancellationToken) =>
        (await ServicesAsync(cancellationToken).ConfigureAwait(false)).Any(s => s.Service == "caddy" && s.Running && s.PublishedPorts.Contains(port));

    /// <summary>Whether both images of <paramref name="tag"/> are in the local Docker.</summary>
    public async Task<bool> ImagesPresentAsync(string tag, CancellationToken cancellationToken)
    {
        var inspect = await RunAsync(["image", "inspect", "--format", "{{.Id}}", $"ghcr.io/orvanohq/orvano:{tag}", $"ghcr.io/orvanohq/orvano-executor:{tag}"],
            cancellationToken).ConfigureAwait(false);
        return inspect.Succeeded;
    }

    /// <summary>
    /// Removes the executor's sandbox containers and networks labeled with this stack's instance, and with
    /// <paramref name="images"/> its build images too (AC-15, AC-18). Nothing of another instance is named. Answers what
    /// Docker kept.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveSandboxObjectsAsync(bool images, CancellationToken cancellationToken)
    {
        var label = $"label=orvano.instance={stack.Instance}";
        string?[] kept =
        [
            await RemoveAsync("sandbox containers", ["rm", "-f"], List("ps", "-aq"), cancellationToken).ConfigureAwait(false),
            await RemoveAsync("sandbox networks", ["network", "rm"], List("network", "ls", "-q"), cancellationToken).ConfigureAwait(false),
            images ? await RemoveAsync("build images", ["image", "rm", "-f"], List("image", "ls", "-q"), cancellationToken).ConfigureAwait(false) : null,
        ];
        return [.. kept.OfType<string>()];

        Func<CancellationToken, Task<IReadOnlyList<string>>> List(params string[] command) =>
            token => ListAsync([.. command, "--filter", label], token);
    }

    public static IReadOnlyList<string> Lines(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    public static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
}
