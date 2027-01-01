using System.Globalization;

namespace Orvano.Cli.Core;

/// <summary>
/// The Docker checks <c>orvano dev</c> (spec 0059) and <c>orvano server init</c> (spec 0089) share: Docker answers with
/// Linux containers, Compose reads <c>!override</c>, and for a server the Engine is new enough and runs as root.
/// Every run is an argument list with the scrubbed environment of <see cref="KeepVariable"/>.
/// </summary>
internal static class DockerChecks
{
    public const string File = "docker";

    /// <summary>The oldest Compose that reads <c>!override</c> (spec 0059, AC-2).</summary>
    public static readonly Version MinimumCompose = new(2, 24, 4);

    /// <summary>The oldest Docker Engine a server install accepts (spec 0089, AC-7).</summary>
    public static readonly Version MinimumEngine = new(25, 0, 0);

    private static readonly string[] RemovedPrefixes = ["ORVANO_", "COMPOSE_", "POSTGRES_"];

    /// <summary>
    /// Whether a variable of the CLI's environment reaches <c>docker</c> (spec 0059, AC-2a): never one named
    /// <c>ORVANO_*</c>, <c>COMPOSE_*</c> or <c>POSTGRES_*</c>, nor one holding <c>__</c> (a .NET setting), so only
    /// <c>.env</c> configures a stack. <c>PATH</c>, <c>HOME</c> and <c>DOCKER_*</c> stay.
    /// </summary>
    public static bool KeepVariable(string name) =>
        !name.Contains("__", StringComparison.Ordinal)
        && !RemovedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public static Task<ProcessResult> RunAsync(CliHost host, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        TextWriter? errorTo = null, TextWriter? outputTo = null) =>
        host.RunProcess(new ProcessRun(File, arguments, errorTo, outputTo, KeepVariable), cancellationToken);

    /// <summary>
    /// Docker answers with Linux containers and Compose is at least <see cref="MinimumCompose"/>; with
    /// <paramref name="server"/> the Engine is at least <see cref="MinimumEngine"/> and neither rootless nor remapped.
    /// <paramref name="command"/> names the command in the messages, such as <c>orvano dev</c>.
    /// </summary>
    public static async Task CheckAsync(CliHost host, string command, bool server, CancellationToken cancellationToken)
    {
        var version = await RunAsync(host, ["version", "--format", "{{.Server.Os}}"], cancellationToken).ConfigureAwait(false);
        if (!version.Started)
        {
            throw CliErrors.DockerUnavailable("Docker is not installed, or docker is not on your PATH.");
        }

        if (version.ExitCode != 0)
        {
            throw CliErrors.DockerUnavailable($"Docker does not answer: {FirstLine(version.Error) ?? "its daemon is not running"}.");
        }

        var os = version.Output.Trim();
        if (os != "linux")
        {
            throw CliErrors.DockerUnavailable($"Docker runs {(os.Length == 0 ? "no" : os)} containers here; {command} needs Linux containers.");
        }

        if (server)
        {
            var engine = await RunAsync(host, ["version", "--format", "{{.Server.Version}}"], cancellationToken).ConfigureAwait(false);
            var found = engine.Succeeded ? engine.Output.Trim() : "";
            if (ParseVersion(found) is not { } parsedEngine || parsedEngine < MinimumEngine)
            {
                throw CliErrors.DockerEngineTooOld(found.Length == 0 ? "of an unknown version" : found);
            }

            var info = await RunAsync(host, ["info", "--format", "{{json .SecurityOptions}}"], cancellationToken).ConfigureAwait(false);
            if (!info.Succeeded)
            {
                throw CliErrors.DockerUnavailable($"docker info failed, so this cannot tell whether Docker runs rootless: {FirstLine(info.Error) ?? "no reason given"}.");
            }

            if (RootlessMode(info.Output) is { } mode)
            {
                throw CliErrors.ServerDockerUnsupported(mode);
            }
        }

        var compose = await RunAsync(host, ["compose", "version", "--short"], cancellationToken).ConfigureAwait(false);
        var composeFound = compose.Succeeded ? compose.Output.Trim() : null;
        if (composeFound is null || ParseVersion(composeFound) is not { } parsed)
        {
            throw CliErrors.DockerComposeTooOld(composeFound is { Length: > 0 } ? composeFound : null);
        }

        if (parsed < MinimumCompose)
        {
            throw CliErrors.DockerComposeTooOld(composeFound);
        }
    }

    /// <summary>
    /// <c>rootless</c> or <c>userns-remap</c> when <c>docker info</c>'s security options name one (spec 0089, AC-7);
    /// <see langword="null"/> for a root Docker.
    /// </summary>
    public static string? RootlessMode(string securityOptions)
    {
        if (securityOptions.Contains("name=rootless", StringComparison.Ordinal))
        {
            return "rootless";
        }

        return securityOptions.Contains("name=userns", StringComparison.Ordinal) ? "with userns-remap" : null;
    }

    /// <summary>A version such as <c>2.35.1</c>, <c>v2.24.4</c>, <c>28.1.1</c> or <c>2.35.1-desktop.1</c>; anything else is null.</summary>
    public static Version? ParseVersion(string text)
    {
        var core = text.Trim().TrimStart('v', 'V');
        var end = core.IndexOfAny(['-', '+', ' ']);
        if (end >= 0)
        {
            core = core[..end];
        }

        var parts = core.Split('.');
        if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0 || p.Length > 9 || !p.All(char.IsAsciiDigit)))
        {
            return null;
        }

        var numbers = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList();
        return new Version(numbers[0], numbers[1], numbers.Count > 2 ? numbers[2] : 0);
    }

    public static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    public static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
}
