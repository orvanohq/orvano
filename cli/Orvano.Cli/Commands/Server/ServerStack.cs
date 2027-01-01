using System.Globalization;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Core;
using Orvano.Wire.Ids;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The stack in the server folder (spec 0089, AC-11, AC-12): every <c>docker compose</c> argument list, the pull, the
/// start, the health wait and orvano's address on the <c>edge</c> network. Every run takes <c>--env-file</c>, the
/// folder's override file when it has one (spec 0102, AC-9: <c>--file</c> turns Compose's own lookup off) and the
/// scrubbed environment of <see cref="DockerChecks.KeepVariable"/>, never a value.
/// </summary>
internal sealed class ServerStack(CliContext context, ServerFolder folder, Redactor redactor, string? composePath = null, string? extraEnvPath = null)
{
    /// <summary>
    /// The same stack read from other files (spec 0095, AC-12): a staged <c>compose.yaml</c>, and a second env file that
    /// Compose reads after <c>.env</c> (its values win). Same project name and directory, so only <c>pull</c> and
    /// <c>--no-deps</c> one off <c>orvano</c> containers run this way; no relative bind is read from the staged folder.
    /// </summary>
    public ServerStack With(string compose, string envOverride) => new(context, folder, redactor, compose, envOverride);

    private const string Guard = "docker-guard";

    public static readonly IReadOnlyList<string> Services = ["caddy", Guard, "docker-socket-proxy", "orvano", "orvano-executor", "postgres"];
    /// <summary>
    /// The services this stack should run: <see cref="Services"/>, less one its compose file does not know yet. A server
    /// checked before its upgrade, or after its rollback, may be older than <c>docker-guard</c> (spec 0101).
    /// </summary>
    public IReadOnlyList<string> Expected()
    {
        var file = composePath ?? folder.ComposePath;
        var hasGuard = !File.Exists(file) || File.ReadLines(file).Any(line => line.TrimEnd() == $"  {Guard}:");
        return hasGuard ? Services : [.. Services.Where(name => name != Guard)];
    }

    /// <summary>Whether a service is none of Orvano's own, so the owner's override added it.</summary>
    public static bool IsExtra(string service) => service != DevDocker.OneShot && !Services.Contains(service, StringComparer.Ordinal);

    public static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(600);
    public static readonly TimeSpan HealthPoll = TimeSpan.FromSeconds(2);

    /// <summary>How long a start that failed waits before it runs <c>up</c> again (a dependency still starting).</summary>
    public static readonly TimeSpan UpRetry = TimeSpan.FromSeconds(20);

    private CliHost Host => context.Host;

    public IReadOnlyList<string> Compose(params IEnumerable<string> rest) =>
    [
        "compose", "--project-name", ServerProbe.Project,
        "--project-directory", folder.Dir,
        "--file", composePath ?? folder.ComposePath,
        .. folder.OverridePath is { } own ? ["--file", own] : Array.Empty<string>(),
        "--env-file", folder.EnvPath,
        .. extraEnvPath is null ? Array.Empty<string>() : ["--env-file", extraEnvPath],
        .. rest,
    ];

    /// <summary>Reads the files together and runs nothing: <c>config --quiet</c> prints no value.</summary>
    public IReadOnlyList<string> ConfigArguments => Compose("config", "--quiet");

    /// <summary>
    /// What stops these files from running <paramref name="version"/> with the owner's override (spec 0102, AC-9), or
    /// <see langword="null"/>: Compose cannot read them (its words, redacted), or the override pins one of Orvano's images
    /// to another version, which would leave the old one running after an upgrade. Asked before anything changes.
    /// </summary>
    public async Task<string?> OverrideProblemAsync(string version, CancellationToken cancellationToken)
    {
        if (folder.OverridePath is null)
        {
            return null;
        }

        var config = await RunAsync(ConfigArguments, passThrough: false, cancellationToken).ConfigureAwait(false);
        if (!config.Succeeded)
        {
            return redactor.Clean(DockerChecks.LastLine(config.Error) ?? $"docker compose config exited with {config.ExitCode}");
        }

        // Prints image names only, never a value of the environment.
        var images = await RunAsync(Compose("config", "--images"), passThrough: false, cancellationToken).ConfigureAwait(false);
        if (!images.Succeeded)
        {
            return redactor.Clean(DockerChecks.LastLine(images.Error) ?? $"docker compose config --images exited with {images.ExitCode}");
        }

        var pinned = images.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(image => IsVersioned(image) && ServerUpgrade.ImageTag(image) != version);
        return pinned is null ? null : redactor.Clean($"it sets the image {pinned}, so that part would not run {version}. Remove its image line.");
    }

    // Orvano's own images, also from a mirror; the owner may well run another Caddy or Postgres.
    private static bool IsVersioned(string image)
    {
        var name = image.Split('@')[0];
        name = name[(name.LastIndexOf('/') + 1)..].Split(':')[0];
        return image.StartsWith("ghcr.io/orvanohq/", StringComparison.Ordinal) || name is "orvano" or "orvano-executor";
    }

    public IReadOnlyList<string> PullArguments => Compose("pull", "--policy", "missing");

    public IReadOnlyList<string> UpArguments => Compose("up", "--detach", "--remove-orphans");

    // Compose's progress goes to stderr through the redactor (AC-17); with --json it is kept off the terminal.
    private Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, bool passThrough, CancellationToken cancellationToken) =>
        DockerChecks.RunAsync(Host, arguments, cancellationToken,
            errorTo: passThrough && !context.Json ? Host.Error : null, outputTo: passThrough && !context.Json ? Host.Error : null);

    /// <summary><c>pull --policy missing</c> (AC-11): a failure is <c>cli.server_images_unavailable</c>.</summary>
    public async Task PullAsync(string tag, CancellationToken cancellationToken)
    {
        context.Output.Notice($"Pulling the Orvano {tag} images. This can take a few minutes.");
        var pull = await RunAsync(PullArguments, passThrough: true, cancellationToken).ConfigureAwait(false);
        if (!pull.Succeeded)
        {
            throw CliErrors.ServerImagesUnavailable(tag, redactor.Clean(DockerChecks.FirstLine(pull.Error) ?? $"docker compose pull exited with {pull.ExitCode}"));
        }
    }

    /// <summary>
    /// <c>up --detach</c>, then <c>ps</c> every 2 seconds until every service runs healthy (AC-11). An unhealthy
    /// service, or an <c>up</c> that stopped on a dependency still starting, is waited out until the deadline; a
    /// service that exited, or the deadline, is <c>cli.server_start_failed</c>. Only Orvano's own services count: one the
    /// override adds may be a job that ends (spec 0102, AC-9).
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        context.Output.Notice("Starting Orvano. The first start runs the database migrations and can take a few minutes.");
        var deadline = Host.Time.GetUtcNow() + HealthTimeout;
        var up = await RunAsync(UpArguments, passThrough: true, cancellationToken).ConfigureAwait(false);
        var lastUp = Host.Time.GetUtcNow();
        var upError = up.Succeeded ? null : DockerChecks.LastLine(up.Error) ?? $"docker compose up exited with {up.ExitCode}";
        while (true)
        {
            var services = await ServicesAsync(cancellationToken).ConfigureAwait(false);
            if (upError is not null && services.Count == 0)
            {
                throw CliErrors.ServerStartFailed(redactor.Clean(upError), folder.Dir);
            }

            var exited = services.Where(s => s.State is "exited" or "dead" && !IsExtra(s.Service)).Select(s => s.Service).ToList();
            if (exited.Count > 0)
            {
                throw CliErrors.ServerStartFailed($"{Join(exited)} stopped.", folder.Dir);
            }

            var waiting = Expected().Where(name => services.FirstOrDefault(s => s.Service == name) is not { Healthy: true }).ToList();
            if (waiting.Count == 0)
            {
                return;
            }

            var now = Host.Time.GetUtcNow();
            if (now >= deadline)
            {
                var said = upError is null ? "" : $" docker compose up said: {redactor.Clean(upError)}";
                throw CliErrors.ServerStartFailed(
                    $"{Join(waiting)} {(waiting.Count == 1 ? "was" : "were")} not healthy within {HealthTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} seconds.{said}", folder.Dir);
            }

            // A service Compose never created: its dependency was not healthy yet when up ran. Run up again.
            if (waiting.Any(name => services.All(s => s.Service != name)) && now - lastUp >= UpRetry)
            {
                up = await RunAsync(UpArguments, passThrough: false, cancellationToken).ConfigureAwait(false);
                lastUp = Host.Time.GetUtcNow();
                upError = up.Succeeded ? null : DockerChecks.LastLine(up.Error) ?? upError;
            }

            await Host.Delay(HealthPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every service's state, health, image and age from <c>ps --all --format json</c>.</summary>
    public async Task<IReadOnlyList<ComposeService>> ServicesAsync(CancellationToken cancellationToken)
    {
        var ps = await RunAsync(Compose("ps", "--all", "--format", "json"), passThrough: false, cancellationToken).ConfigureAwait(false);
        if (!ps.Succeeded)
        {
            throw CliErrors.DockerUnavailable($"docker compose ps failed: {redactor.Clean(DockerChecks.FirstLine(ps.Error) ?? "no reason given")}.");
        }

        return DevDocker.ParseServices(ps.Output);
    }

    /// <summary>
    /// orvano's address on the <c>edge</c> network (AC-12): the container from <c>ps -q orvano</c>, the network by its
    /// Compose labels, and only that network's <c>IPAddress</c> from <c>inspect --format</c>; <see langword="null"/> when any
    /// step answers nothing.
    /// </summary>
    public async Task<string?> OrvanoAddressAsync(CancellationToken cancellationToken)
    {
        var container = await RunAsync(Compose("ps", "--quiet", "orvano"), passThrough: false, cancellationToken).ConfigureAwait(false);
        var id = container.Succeeded ? DockerChecks.FirstLine(container.Output) : null;
        var network = await DockerChecks.RunAsync(Host,
            ["network", "ls", "--filter", $"label=com.docker.compose.project={ServerProbe.Project}", "--filter", "label=com.docker.compose.network=edge", "--format", "{{.Name}}"],
            cancellationToken).ConfigureAwait(false);
        var name = network.Succeeded ? DockerChecks.FirstLine(network.Output) : null;
        if (id is null || name is null || !IsDockerName(id) || !IsDockerName(name))
        {
            return null;
        }

        var inspect = await DockerChecks.RunAsync(Host,
            ["inspect", "--format", $"{{{{with index .NetworkSettings.Networks \"{name}\"}}}}{{{{.IPAddress}}}}{{{{end}}}}", id], cancellationToken).ConfigureAwait(false);
        var address = inspect.Succeeded ? DockerChecks.FirstLine(inspect.Output) : null;
        return address is not null && System.Net.IPAddress.TryParse(address, out var parsed) ? parsed.ToString() : null;
    }

    // ---- Spec 0092, AC-16: the backup commands inside the orvano image ------------------------------------------

    /// <summary>Where <c>--from</c> is mounted, read only, in the one off container.</summary>
    public const string SourceMount = "/restore-source";

    /// <summary><c>exec</c> in the running <c>orvano</c>: the image's own <c>dotnet Orvano.Host.dll</c> with <paramref name="command"/>.</summary>
    public IReadOnlyList<string> ExecArguments(IReadOnlyList<string> command) =>
        Compose(["exec", "-T", "orvano", "dotnet", "Orvano.Host.dll", .. command]);

    /// <summary>
    /// A one off container of the <c>orvano</c> service (<c>run --rm</c>): the service's image, environment, volumes,
    /// networks, user, read only root, <c>/tmp</c> tmpfs, <c>cap_drop</c> and security options, and no published port
    /// (Compose publishes none without <c>--service-ports</c>, and gives a one off container no restart policy). The
    /// entrypoint is the image's own program, named again so a Compose <c>command:</c> can never stand in its place.
    /// <paramref name="source"/>, when set, is mounted read only at <see cref="SourceMount"/>; without
    /// <paramref name="withDependencies"/> nothing else starts (<c>--no-deps</c>).
    /// </summary>
    public IReadOnlyList<string> RunArguments(IReadOnlyList<string> command, string? source, bool withDependencies, string? name = null) =>
        Compose([
            "run", "--rm", .. withDependencies ? Array.Empty<string>() : ["--no-deps"], "-T",
            .. name is null ? Array.Empty<string>() : ["--name", name],
            .. source is null ? Array.Empty<string>() : ["--volume", $"{source}:{SourceMount}:ro"],
            "--entrypoint", "dotnet", "orvano", "Orvano.Host.dll", .. command,
        ]);

    public IReadOnlyList<string> StopOrvanoArguments => Compose("stop", "orvano");

    public IReadOnlyList<string> PostgresUpArguments => Compose("up", "--detach", "--wait", "postgres");

    /// <summary>Whether the <c>orvano</c> service has a running container (<c>ps</c> lists running containers only).</summary>
    public async Task<bool> OrvanoRunningAsync(CancellationToken cancellationToken)
    {
        var ps = await RunAsync(Compose("ps", "--quiet", "orvano"), passThrough: false, cancellationToken).ConfigureAwait(false);
        if (!ps.Succeeded)
        {
            throw CliErrors.DockerUnavailable($"docker compose ps failed: {redactor.Clean(DockerChecks.FirstLine(ps.Error) ?? "no reason given")}.");
        }

        return DockerChecks.FirstLine(ps.Output) is not null;
    }

    /// <summary>Whether <c>orvano</c> itself runs healthy on the image tag <paramref name="version"/>, whatever the other services do.</summary>
    public async Task<bool> OrvanoHealthyOnAsync(string version, CancellationToken cancellationToken)
    {
        var services = await ServicesAsync(cancellationToken).ConfigureAwait(false);
        return services.FirstOrDefault(s => s.Service == "orvano") is { Healthy: true } orvano && ServerUpgrade.ImageTag(orvano.Image) == version;
    }

    /// <summary>
    /// Whether <c>orvano</c> may have run, and so written, after <paramref name="backup"/> began (spec 0095, AC-14): it runs
    /// now, or its container last stopped later than the time in the backup's ID. Anything Docker does not tell counts as yes.
    /// </summary>
    public async Task<bool> OrvanoRanSinceAsync(BackupId backup, CancellationToken cancellationToken)
    {
        var ps = await RunAsync(Compose("ps", "--all", "--quiet", "orvano"), passThrough: false, cancellationToken).ConfigureAwait(false);
        var ids = ps.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!ps.Succeeded || ids.Length == 0 || !ids.All(IsDockerName))
        {
            return true;
        }

        // The label is "True" on a one off container, such as the backup's own, which is not the service.
        var inspect = await DockerChecks.RunAsync(Host,
            ["inspect", "--format", "{{index .Config.Labels \"com.docker.compose.oneoff\"}} {{.State.Running}} {{.State.FinishedAt}}", .. ids], cancellationToken).ConfigureAwait(false);
        var states = inspect.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("True ", StringComparison.Ordinal)).ToList();
        // An ID is a UUID version 7: its first 48 bits are its time in milliseconds.
        var began = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(backup.Value.ToString("N")[..12], 16));
        return !inspect.Succeeded || states.Count == 0
            || !states.All(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [.., "false", var stopped]
                && DateTimeOffset.TryParse(stopped, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at < began);
    }

    /// <summary>Starts <c>postgres</c> alone and waits until it is healthy.</summary>
    public async Task PostgresUpAsync(CancellationToken cancellationToken)
    {
        var up = await RunAsync(PostgresUpArguments, passThrough: true, cancellationToken).ConfigureAwait(false);
        if (!up.Succeeded)
        {
            throw CliErrors.ServerStartFailed(
                $"postgres did not start: {redactor.Clean(DockerChecks.LastLine(up.Error) ?? $"docker compose up exited with {up.ExitCode}")}", folder.Dir);
        }
    }

    /// <summary>Stops the <c>orvano</c> service (a stopped container stays stopped whatever its restart policy).</summary>
    public async Task StopOrvanoAsync(CancellationToken cancellationToken)
    {
        var stop = await RunAsync(StopOrvanoArguments, passThrough: true, cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            throw CliErrors.DockerUnavailable($"docker compose stop orvano failed: {redactor.Clean(DockerChecks.FirstLine(stop.Error) ?? $"exit code {stop.ExitCode}")}.");
        }
    }

    /// <summary>
    /// Runs a backup command (AC-14) and reads its JSON lines as they come; each progress stage goes to
    /// <paramref name="onStage"/>. Its stderr is kept, never passed through, and only its last line is ever shown, redacted.
    /// </summary>
    public async Task<BackupOutcome> RunBackupCommandAsync(IReadOnlyList<string> arguments, Action<string> onStage, CancellationToken cancellationToken)
    {
        using var lines = new BackupLines(onStage);
        var run = await DockerChecks.RunAsync(Host, arguments, cancellationToken, outputTo: lines).ConfigureAwait(false);
        return Outcome(run, lines);
    }

    /// <summary>The name of a restore's container in a plan; a run puts a new ID in its place.</summary>
    public const string RestoreName = "orvano-restore-<id>";

    /// <summary>
    /// <c>backup restore</c> in a one off container with a name of its own, removed when the command is stopped (Ctrl-C): it
    /// would go on without its client, and a second restore could start beside it. A rerun finishes what it left.
    /// </summary>
    public Task<BackupOutcome> RunRestoreAsync(IReadOnlyList<string> command, string? source, Action<string> onStage, CancellationToken cancellationToken)
    {
        var name = RestoreName.Replace("<id>", Guid.NewGuid().ToString("N"), StringComparison.Ordinal);
        return RunTimedCommandAsync(RunArguments(command, source, withDependencies: false, name), name, Timeout.InfiniteTimeSpan, onStage, cancellationToken);
    }

    /// <summary>
    /// <see cref="RunBackupCommandAsync"/> with a deadline (spec 0095, AC-13): past <paramref name="timeout"/> the one off
    /// container named <paramref name="name"/> is killed, and the outcome has no result and <see cref="TimedOutExitCode"/>.
    /// </summary>
    public async Task<BackupOutcome> RunTimedCommandAsync(IReadOnlyList<string> arguments, string name, TimeSpan timeout, Action<string> onStage, CancellationToken cancellationToken)
    {
        using var lines = new BackupLines(onStage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var run = await DockerChecks.RunAsync(Host, arguments, deadline.Token, outputTo: lines).ConfigureAwait(false);
            return Outcome(run, lines);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await DockerChecks.RunAsync(Host, ["rm", "--force", name], CancellationToken.None).ConfigureAwait(false);
            return new BackupOutcome(TimedOutExitCode, $"no end within {timeout.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes", null, null);
        }
        catch (OperationCanceledException)
        {
            // Ctrl-C: the container would go on without its client, so it goes too; a resume runs the command again.
            await DockerChecks.RunAsync(Host, ["rm", "--force", name], CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The exit code a timed out command reports (no process ends with it).</summary>
    public const int TimedOutExitCode = -2;

    private BackupOutcome Outcome(ProcessResult run, BackupLines lines)
    {
        lines.Flush();
        if (!run.Started)
        {
            throw CliErrors.DockerUnavailable("Docker is not installed, or docker is not on your PATH.");
        }

        return new BackupOutcome(run.ExitCode, redactor.CleanOrNull(DockerChecks.LastLine(run.Error)), lines.Result, lines.Failure);
    }

    // A container ID or network name as Docker writes them; anything else never reaches a template.
    private static bool IsDockerName(string text) => text.Length is > 0 and <= 128 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static string Join(List<string> names) => names.Count switch
    {
        1 => names[0],
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
    };
}

/// <summary>How a backup command inside the image ended: its exit code, its last stderr line (redacted), its result or its error.</summary>
internal sealed record BackupOutcome(int ExitCode, string? LastError, System.Text.Json.JsonElement? Result, BackupFailure? Failure);
