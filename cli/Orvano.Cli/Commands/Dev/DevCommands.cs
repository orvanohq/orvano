using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Dev;

/// <summary>
/// <c>orvano dev</c> (spec 0059): a full local Orvano in Docker with dev defaults. <c>orvano dev</c> is <c>up</c>;
/// <c>stop</c>, <c>status</c>, <c>logs</c> and <c>reset</c> manage the stack named by <c>--name</c>.
/// </summary>
internal static class DevCommands
{
    public static Command Create(CliHost host)
    {
        var dev = new Command("dev", "Run a full local Orvano in Docker: plain HTTP on 127.0.0.1, an inbox at /mail/, a seeded admin, the CLI signed in and a project ready.");
        AddUp(host, dev);

        var up = new Command("up", "Start the local stack, or carry on where it stopped (the same as orvano dev).");
        AddUp(host, up);
        dev.Add(up);

        var stopName = NameOption();
        var stop = new Command("stop", "Stop the local stack. Its data stays; orvano dev starts it again.") { stopName };
        stop.SetAction(Cli.Action(host, (context, parse, cancellationToken) => StopAsync(context, Named(context, parse.GetValue(stopName)), cancellationToken)));
        dev.Add(stop);

        var statusName = NameOption();
        var showPassword = new Option<bool>("--show-password") { Description = "Print the admin's password too." };
        var status = new Command("status", "Report the local stack's state, services, URLs and admin.") { statusName, showPassword };
        status.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            StatusAsync(context, Named(context, parse.GetValue(statusName)), parse.GetValue(showPassword), cancellationToken)));
        dev.Add(status);

        var logsName = NameOption();
        var services = new Argument<string[]>("service") { Description = "Only these services, such as orvano or mailpit.", Arity = ArgumentArity.ZeroOrMore };
        var follow = new Option<bool>("--follow", "-f") { Description = "Keep printing new lines until Ctrl+C." };
        var tail = new Option<int>("--tail") { Description = "How many recent lines of each service to print.", DefaultValueFactory = _ => 200 };
        var logs = new Command("logs", "Print the local stack's logs.") { services, logsName, follow, tail };
        logs.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            LogsAsync(context, Named(context, parse.GetValue(logsName)), parse.GetValue(services) ?? [], parse.GetValue(follow), parse.GetValue(tail), cancellationToken)));
        dev.Add(logs);

        var resetName = NameOption();
        var yes = new Option<bool>("--yes", "-y") { Description = "Do not ask: delete the stack and all its data." };
        var reset = new Command("reset", "Delete the local stack with all its data, so the next orvano dev starts from nothing.") { resetName, yes };
        reset.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ResetAsync(context, Named(context, parse.GetValue(resetName)), parse.GetValue(yes), cancellationToken)));
        dev.Add(reset);
        return dev;
    }

    private static Option<string?> NameOption() =>
        new("--name") { Description = $"The local stack, when you run more than one. Default: {DevStack.DefaultName}." };

    private static void AddUp(CliHost host, Command command)
    {
        var name = NameOption();
        var port = new Option<int?>("--port") { Description = $"The port on 127.0.0.1. Default: {DevStack.DefaultPort}, or the one the stack used last." };
        var imageTag = new Option<string?>("--image-tag") { Description = "Run these Orvano images instead of the ones matching this CLI's version." };
        var registry = new Option<string?>("--runtime-registry") { Description = "Where the executor finds the function runtime images (ORVANO_RUNTIME_REGISTRY)." };
        var email = new Option<string?>("--email") { Description = $"The admin's email, on first start. Default: {DevStack.DefaultEmail}." };
        var projectName = new Option<string?>("--project-name") { Description = $"The project to create, on first start. Default: {DevStack.DefaultProjectName}." };
        var link = new Option<bool>("--link") { Description = "Link this folder to the project, as orvano link does." };
        var waitTimeout = new Option<int>("--wait-timeout") { Description = "Seconds to wait for every service to be healthy.", DefaultValueFactory = _ => 300 };
        command.Add(name);
        command.Add(port);
        command.Add(imageTag);
        command.Add(registry);
        command.Add(email);
        command.Add(projectName);
        command.Add(link);
        command.Add(waitTimeout);
        command.SetAction(Cli.Action(host, (context, parse, cancellationToken) => UpAsync(context, new UpRequest(
            Named(context, parse.GetValue(name)),
            parse.GetValue(port),
            parse.GetValue(imageTag),
            parse.GetValue(registry),
            parse.GetValue(email),
            parse.GetValue(projectName),
            parse.GetValue(link),
            parse.GetValue(waitTimeout)), cancellationToken)));
    }

    private sealed record UpRequest(DevStack Stack, int? Port, string? ImageTag, string? Registry, string? Email, string? ProjectName, bool Link, int WaitTimeout);

    /// <summary>The stack named by <c>--name</c>; <c>--url</c> is refused, since the local URL comes from <c>--port</c> (AC-19).</summary>
    private static DevStack Named(CliContext context, string? name)
    {
        if (context.UrlFlag is not null)
        {
            throw CliErrors.Usage("orvano dev takes no --url: the local stack is always at http://localhost:<port>.", "Pick the port with orvano dev --port <port>.");
        }

        var chosen = name ?? DevStack.DefaultName;
        if (!DevStack.IsName(chosen))
        {
            throw CliErrors.Usage($"--name {chosen} is not a local stack name.", "Use a lowercase letter followed by up to 12 lowercase letters or digits, such as --name shop.");
        }

        return new DevStack(context.Host, context.Config.Folder, chosen);
    }

    // ---- up (AC-1 to AC-14) -------------------------------------------------------------------------------------

    private static async Task UpAsync(CliContext context, UpRequest request, CancellationToken cancellationToken)
    {
        var stack = request.Stack;
        var tagFlag = request.ImageTag is null ? null : DevStack.NormalizeTag(request.ImageTag)
            ?? throw CliErrors.Usage($"--image-tag {request.ImageTag} is not an image tag.", "Pass a version such as 0.4.0.");
        if (request.Port is { } flagPort && flagPort is < 1024 or > 65535)
        {
            throw CliErrors.Usage($"--port {flagPort} is outside 1024 to 65535.", "Pick a port such as --port 7481.");
        }

        if (request.Email is { } email && !IsAccountEmail(email))
        {
            throw CliErrors.Usage($"--email {email} is not an email address.", "Pass an address such as --email you@example.com.");
        }

        if (request.ProjectName is { } projectName && (projectName.Trim().Length is 0 or > 63 || projectName.Any(char.IsControl)))
        {
            throw CliErrors.Usage("--project-name must be 1 to 63 characters with no control characters.", "Pass a name such as --project-name shop.");
        }

        if (request.WaitTimeout < 1)
        {
            throw CliErrors.Usage("--wait-timeout must be at least 1 second.");
        }

        if (request.Registry is { } givenRegistry && (givenRegistry.Trim().Length == 0 || givenRegistry.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
        {
            throw CliErrors.Usage($"--runtime-registry {givenRegistry} is not a registry.", "Pass a registry such as ghcr.io/orvanohq.");
        }

        using var held = context.DryRun ? null : stack.Lock();
        var docker = new DevDocker(context.Host, stack);
        await docker.CheckAsync(cancellationToken).ConfigureAwait(false);

        var stored = stack.ReadState();
        var env = stack.ReadEnv();
        var exists = await docker.ProjectExistsAsync(cancellationToken).ConfigureAwait(false);
        if (exists && (stored is null || env is null || DevStack.SecretNames.Any(secret => !env.Any(v => v.Key == secret && v.Value.Length > 0))))
        {
            throw CliErrors.DevStateLost(stack.Name);
        }

        // Data and state that belong together; anything else starts from nothing.
        var state = exists ? stored : null;
        var created = state is null;

        var tag = tagFlag
            ?? (state is { ImageTagSource: DevStack.TagFromFlag } ? state.ImageTag : null)
            ?? DevStack.NormalizeTag(context.Host.Version)
            ?? throw CliErrors.Usage($"This CLI's version {context.Host.Version} is not an image tag.", "Pass --image-tag <version>.");
        if (state is not null && state.ImageTag != tag)
        {
            throw CliErrors.DevVersionChanged(stack.Name, state.ImageTag, tag);
        }

        var port = request.Port ?? state?.Port ?? DevStack.DefaultPort;
        if (!context.Host.IsPortFree(port) && !await docker.HoldsPortAsync(port, cancellationToken).ConfigureAwait(false))
        {
            throw CliErrors.DevPortInUse(port);
        }

        if (!await docker.ImagesPresentAsync(tag, cancellationToken).ConfigureAwait(false) && tag.Contains("-dev", StringComparison.Ordinal))
        {
            throw CliErrors.DevImagesMissing(tag);
        }

        if (state is not null)
        {
            if (request.Email is { } ignoredEmail && !string.Equals(ignoredEmail, state.Admin.Email, StringComparison.OrdinalIgnoreCase))
            {
                context.Output.Notice($"--email was ignored: the local admin is already {state.Admin.Email}.");
            }

            if (request.ProjectName is { } ignoredName && state.Project is { } existing && ignoredName != existing.Name)
            {
                context.Output.Notice($"--project-name was ignored: the local project is already {existing.Name}.");
            }
        }

        var url = DevStack.UrlFor(port);
        var registry = request.Registry?.Trim() ?? state?.RuntimeRegistry;
        var compose = docker.Compose("up", "-d", "--wait", "--wait-timeout", request.WaitTimeout.ToString(CultureInfo.InvariantCulture), "--remove-orphans");
        if (context.DryRun)
        {
            PrintPlan(context, stack, "up", [compose], UpSteps(context, state, url, request.Link));
            return;
        }

        if (state is null)
        {
            state = new DevState
            {
                Name = stack.Name,
                CreatedAt = context.Host.Time.GetUtcNow(),
                SandboxPool = stack.FreeSandboxPool(),
                Admin = new DevAdmin { Email = request.Email ?? DevStack.DefaultEmail, Password = DevStack.RandomText(DevStack.PasswordAlphabet, DevStack.PasswordLength) },
            };
            env = [.. DevStack.NewSecrets()];
        }

        state.Port = port;
        state.ImageTag = tag;
        state.ImageTagSource = tagFlag is not null ? DevStack.TagFromFlag : created ? DevStack.TagFromCli : state.ImageTagSource;
        state.RuntimeRegistry = registry;

        // The admin's password is on disk before anything can claim with it.
        stack.WriteAssets();
        stack.WriteEnv(EnvFor(env!, stack, state));
        stack.WriteState(state);

        var progress = context.Json ? null : context.Host.Error;
        var run = await docker.RunAsync(compose, cancellationToken, errorTo: progress, outputTo: progress).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            throw await StartFailedAsync(docker, stack, run, cancellationToken).ConfigureAwait(false);
        }

        var seed = new DevSeed(context, stack, state, url);
        var setupToken = env!.First(v => v.Key == "ORVANO_SETUP_TOKEN").Value;
        await seed.RunAsync(setupToken, cancellationToken).ConfigureAwait(false);
        var project = await seed.EnsureProjectAsync(request.ProjectName?.Trim() ?? DevStack.DefaultProjectName, cancellationToken).ConfigureAwait(false);

        string? linked = null;
        if (request.Link)
        {
            context.Root.WriteLink(new LinkFile(1, url, project.Id, project.Name));
            linked = context.Root.LinkPath;
        }

        var password = state.Admin.Shown ? null : state.Admin.Password;
        if (!state.Admin.Shown)
        {
            state.Admin.Shown = true;
            stack.WriteState(state);
        }

        var result = new DevUpResult(stack.Name, "running", url, $"{url}/console/", $"{url}/mail/", tag, new DevAdminResult(state.Admin.Email, password), project, linked, created);
        context.Output.Result(result, DevJsonContext.Default.DevUpResult, text => PrintUp(text, stack, result));
    }

    private static List<KeyValuePair<string, string>> EnvFor(List<KeyValuePair<string, string>> env, DevStack stack, DevState state)
    {
        var managed = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ORVANO_VERSION"] = state.ImageTag,
            ["ORVANO_DEV_PORT"] = state.Port.ToString(CultureInfo.InvariantCulture),
            ["ORVANO_PUBLIC_URL"] = DevStack.UrlFor(state.Port),
            ["ORVANO_SANDBOX_INSTANCE"] = stack.Instance,
            ["ORVANO_SANDBOX_SUBNET_POOL"] = state.SandboxPool,
            ["ORVANO_RUNTIME_REGISTRY"] = state.RuntimeRegistry,
        };
        var lines = env.Where(v => !managed.ContainsKey(v.Key)).ToList();
        lines.InsertRange(0, managed.Where(m => m.Value is not null).Select(m => new KeyValuePair<string, string>(m.Key, m.Value!)));
        return lines;
    }

    private static async Task<CliException> StartFailedAsync(DevDocker docker, DevStack stack, ProcessResult run, CancellationToken cancellationToken)
    {
        IReadOnlyList<ComposeService> services = [];
        try
        {
            services = await docker.ServicesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CliException)
        {
        }

        var failing = services.Where(s => !s.Healthy).Select(s => s.Service).ToList();
        var detail = failing.Count > 0
            ? $"The local stack did not start: {string.Join(", ", failing)} {(failing.Count == 1 ? "is" : "are")} not healthy."
            : $"The local stack did not start: docker compose up failed{(DevDocker.LastLine(run.Error) is { } line ? $" ({line})" : "")}.";
        return CliErrors.DevStartFailed(detail, stack.Name);
    }

    private static List<string> UpSteps(CliContext context, DevState? state, string url, bool link)
    {
        var steps = new List<string>();
        if (state is null)
        {
            steps.Add("write new secrets and an admin password");
        }

        steps.Add("start the stack and wait until it is healthy");
        if (state is not { Claimed: true })
        {
            steps.Add("claim the instance as the local admin");
        }

        steps.Add(context.Config.Load().Instances.ContainsKey(url) ? "check the saved CLI login" : "sign the CLI in");
        if (state is not { SmtpSaved: true })
        {
            steps.Add("save the SMTP settings for the inbox");
        }

        if (state?.Project is null)
        {
            steps.Add("create the project");
        }

        if (link)
        {
            steps.Add("link this folder to the project");
        }

        return steps;
    }

    private static void PrintUp(TextWriter text, DevStack stack, DevUpResult result)
    {
        text.WriteLine($"Orvano {result.ImageTag} is running at {result.Url}{(stack.Name == DevStack.DefaultName ? "" : $" (local stack {stack.Name})")}.");
        text.WriteLine($"  Console:  {result.ConsoleUrl}");
        text.WriteLine($"  Inbox:    {result.MailUrl}");
        text.WriteLine($"  Admin:    {result.Admin.Email}");
        if (result.Admin.Password is { } password)
        {
            text.WriteLine($"  Password: {password}");
            text.WriteLine($"            Shown only now. See it again with {CliErrors.DevCommandFor("status", stack.Name)} --show-password.");
        }

        if (result.Project is { } project)
        {
            text.WriteLine($"  Project:  {project.Name} ({project.Id})");
        }

        if (result.Linked is { } linked)
        {
            text.WriteLine($"  Linked:   {linked}");
        }

        text.WriteLine($"The CLI is signed in to {result.Url}.");
        text.WriteLine(result.Linked is not null
            ? "Next: write a migration with orvano db migrate new <name>, then apply it with orvano db migrate up."
            : $"Next: in your app's folder, run orvano link --url {result.Url} --project {result.Project?.Name}.");
    }

    private static bool IsAccountEmail(string email)
    {
        var at = email.IndexOf('@', StringComparison.Ordinal);
        return email.Length is >= 3 and <= 254 && at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1 && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }

    // ---- stop (AC-15) -------------------------------------------------------------------------------------------

    private static async Task StopAsync(CliContext context, DevStack stack, CancellationToken cancellationToken)
    {
        using var held = context.DryRun ? null : stack.Lock();
        var docker = new DevDocker(context.Host, stack);
        await docker.CheckAsync(cancellationToken).ConfigureAwait(false);
        var services = await docker.ServicesAsync(cancellationToken).ConfigureAwait(false);
        var wasRunning = services.Any(s => s.Running);
        var useFiles = stack.ReadState() is not null && stack.ReadEnv() is not null;
        var down = useFiles ? docker.Compose("down") : docker.ComposeByName("down");
        if (context.DryRun)
        {
            PrintPlan(context, stack, "stop", services.Count > 0 ? [down] : [],
                services.Count > 0 ? ["stop the stack (its data stays)", "remove the stack's sandbox containers and networks"] : ["nothing: the stack is not running"]);
            return;
        }

        if (services.Count > 0)
        {
            if (useFiles)
            {
                stack.WriteAssets();
            }

            var run = await docker.RunAsync(down, cancellationToken, errorTo: context.Json ? null : context.Host.Error).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                throw CliErrors.DevStartFailed($"docker compose down failed{(DevDocker.LastLine(run.Error) is { } line ? $" ({line})" : "")}.", stack.Name);
            }
        }

        var kept = await docker.RemoveSandboxObjectsAsync(images: false, cancellationToken).ConfigureAwait(false);
        if (kept.Count > 0)
        {
            throw CliErrors.DevNotRemoved(kept, "stop", stack.Name);
        }

        var result = new DevStopResult(stack.Name, wasRunning);
        context.Output.Result(result, DevJsonContext.Default.DevStopResult, text => text.WriteLine(wasRunning
            ? $"Stopped the local stack {stack.Name}. Its data stays; {CliErrors.DevCommandFor("up", stack.Name)} starts it again."
            : $"The local stack {stack.Name} is not running."));
    }

    // ---- status (AC-16) -----------------------------------------------------------------------------------------

    private static async Task StatusAsync(CliContext context, DevStack stack, bool showPassword, CancellationToken cancellationToken)
    {
        var docker = new DevDocker(context.Host, stack);
        await docker.CheckAsync(cancellationToken).ConfigureAwait(false);
        var services = await docker.ServicesAsync(cancellationToken).ConfigureAwait(false);
        var state = stack.ReadState();
        var stateName = services.Count switch
        {
            0 when (await docker.VolumesAsync(cancellationToken).ConfigureAwait(false)).Count > 0 => "stopped",
            0 => "not_created",
            _ when services.All(s => s.Healthy) => "running",
            _ when services.Any(s => s.Running) => "unhealthy",
            _ => "stopped",
        };

        var url = state is null ? null : DevStack.UrlFor(state.Port);
        var result = new DevStatusResult(
            stack.Name,
            stateName,
            url,
            url is null ? null : $"{url}/mail/",
            state?.ImageTag,
            state is null ? null : new DevAdminResult(state.Admin.Email, showPassword ? state.Admin.Password : null),
            state?.Project,
            [.. services.Select(s => new DevServiceStatus(s.Service, s.State, s.Health is { Length: > 0 } health ? health : null))]);
        context.Output.Result(result, DevJsonContext.Default.DevStatusResult, text =>
        {
            text.WriteLine($"Local stack {stack.Name}: {stateName.Replace('_', ' ')}.");
            if (url is not null)
            {
                text.WriteLine($"  URL:      {url}");
                text.WriteLine($"  Inbox:    {url}/mail/");
                text.WriteLine($"  Image:    {state!.ImageTag}");
                text.WriteLine($"  Admin:    {state.Admin.Email}");
                if (showPassword)
                {
                    text.WriteLine($"  Password: {state.Admin.Password}");
                }

                if (state.Project is { } project)
                {
                    text.WriteLine($"  Project:  {project.Name} ({project.Id})");
                }
            }
            else if (stateName != "not_created")
            {
                text.WriteLine($"  Its state folder {stack.Folder} is missing or damaged.");
            }

            foreach (var service in result.Services)
            {
                text.WriteLine($"  {service.Service,-22}{service.State}{(service.Health is { } health ? $", {health}" : "")}");
            }
        });
    }

    // ---- logs (AC-17) -------------------------------------------------------------------------------------------

    private static async Task LogsAsync(CliContext context, DevStack stack, string[] services, bool follow, int tail, CancellationToken cancellationToken)
    {
        if (context.Json && follow)
        {
            throw CliErrors.Usage("--json and --follow cannot be used together: --json prints one document.", "Drop one of them.");
        }

        if (tail < 0)
        {
            throw CliErrors.Usage("--tail must be 0 or more.");
        }

        var docker = new DevDocker(context.Host, stack);
        await docker.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (!await docker.ProjectExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            throw CliErrors.DevNotCreated(stack.Name);
        }

        var arguments = new List<string> { "logs", "--no-color", "--tail", tail.ToString(CultureInfo.InvariantCulture) };
        if (follow)
        {
            arguments.Add("--follow");
        }

        arguments.Add("--");
        arguments.AddRange(services);
        if (!context.Json)
        {
            var passed = await docker.RunAsync(docker.ComposeByName(arguments), cancellationToken, errorTo: context.Host.Error, outputTo: context.Host.Out).ConfigureAwait(false);
            if (!passed.Succeeded)
            {
                throw CliErrors.Usage($"docker compose logs failed (exit {passed.ExitCode}).", "Check the service names with orvano dev status.");
            }

            return;
        }

        var run = await docker.RunAsync(docker.ComposeByName(arguments), cancellationToken).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            throw CliErrors.Usage($"docker compose logs failed: {DevDocker.LastLine(run.Error) ?? "no reason given"}.", "Check the service names with orvano dev status.");
        }

        context.Output.Result(new DevLogsResult(ParseLogs(run.Output)), DevJsonContext.Default.DevLogsResult, _ => { });
    }

    /// <summary>Compose's <c>service-1  | text</c> lines as service and text.</summary>
    public static IReadOnlyList<DevLogLine> ParseLogs(string output)
    {
        var lines = new List<DevLogLine>();
        foreach (var line in output.Split('\n'))
        {
            var bar = line.IndexOf(" | ", StringComparison.Ordinal);
            if (bar < 0)
            {
                if (line.Trim().Length > 0)
                {
                    lines.Add(new DevLogLine("", line.TrimEnd('\r')));
                }

                continue;
            }

            var service = line[..bar].Trim();
            var dash = service.LastIndexOf('-');
            if (dash > 0 && service[(dash + 1)..].All(char.IsAsciiDigit) && dash < service.Length - 1)
            {
                service = service[..dash];
            }

            lines.Add(new DevLogLine(service, line[(bar + 3)..].TrimEnd('\r')));
        }

        return lines;
    }

    // ---- reset (AC-18) ------------------------------------------------------------------------------------------

    private static async Task ResetAsync(CliContext context, DevStack stack, bool yes, CancellationToken cancellationToken)
    {
        if (!yes && !context.DryRun)
        {
            if (!context.Interactive)
            {
                throw CliErrors.DevResetConfirmation(stack.Name);
            }

            var answer = context.Ask($"This deletes the local stack {stack.Name} and all of its data: tables, files, users and the admin. Type yes to go on: ");
            if (!string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
            {
                throw CliErrors.DevResetConfirmation(stack.Name);
            }
        }

        var held = context.DryRun ? null : stack.Lock();
        try
        {
            var docker = new DevDocker(context.Host, stack);
            await docker.CheckAsync(cancellationToken).ConfigureAwait(false);
            var state = stack.ReadState();
            var url = state is null ? null : DevStack.UrlFor(state.Port);
            var down = docker.ComposeByName("down", "-v", "--remove-orphans");
            if (context.DryRun)
            {
                PrintPlan(context, stack, "reset", [down], [
                    "remove the stack's containers, networks and volumes",
                    "remove the stack's sandbox containers, networks and images",
                    $"delete {stack.Folder}",
                    url is null ? "keep the saved CLI logins (the stack's URL is unknown)" : $"forget the CLI login for {url}",
                ]);
                return;
            }

            // A network alone is a reset that stopped halfway.
            var exists = await docker.ProjectExistsAsync(cancellationToken).ConfigureAwait(false)
                || (await docker.NetworksAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
            if (exists)
            {
                var run = await docker.RunAsync(down, cancellationToken, errorTo: context.Json ? null : context.Host.Error).ConfigureAwait(false);
                if (!run.Succeeded)
                {
                    throw CliErrors.DevStartFailed($"docker compose down failed{(DevDocker.LastLine(run.Error) is { } line ? $" ({line})" : "")}.", stack.Name);
                }

                // A project removed by name alone may leave its volumes: remove those of this project only.
                if (await docker.RemoveAsync("volumes", ["volume", "rm", "-f"], docker.VolumesAsync, cancellationToken).ConfigureAwait(false) is { } volumes)
                {
                    throw CliErrors.DevNotRemoved([volumes], "reset", stack.Name);
                }
            }

            // Before the folder goes: with the admin's password deleted, data that stayed could not be used again.
            var kept = await docker.RemoveSandboxObjectsAsync(images: true, cancellationToken).ConfigureAwait(false);
            if (kept.Count > 0)
            {
                throw CliErrors.DevNotRemoved(kept, "reset", stack.Name);
            }

            var credentialRemoved = false;
            if (url is not null)
            {
                context.Config.Update(file =>
                {
                    credentialRemoved = file.Instances.Remove(url);
                    if (file.DefaultUrl == url)
                    {
                        file.DefaultUrl = null;
                    }
                });
            }

            held?.Dispose();
            held = null;
            stack.Delete();

            var result = new DevResetResult(stack.Name, exists || state is not null, credentialRemoved);
            context.Output.Result(result, DevJsonContext.Default.DevResetResult, text => text.WriteLine(result.Removed
                ? $"Deleted the local stack {stack.Name} and its data. {CliErrors.DevCommandFor("up", stack.Name)} starts a new one."
                : $"There was no local stack {stack.Name}; nothing to delete."));
        }
        finally
        {
            held?.Dispose();
        }
    }

    // ---- --dry-run (AC-19) --------------------------------------------------------------------------------------

    private static void PrintPlan(CliContext context, DevStack stack, string command, IReadOnlyList<IReadOnlyList<string>> commands, IReadOnlyList<string> steps)
    {
        IReadOnlyList<string> files = command == "up"
            ? [.. new[] { DevStack.ComposeFile, DevStack.DevComposeFile, DevStack.CaddyFile, DevStack.EnvFile, DevStack.StateFile }.Select(f => Path.Combine(stack.Folder, f))]
            : [];
        var plan = new DevPlanResult(true, stack.Name, command, stack.Folder, files, [.. commands.Select(DevDocker.Show)], steps);
        context.Output.Result(plan, DevJsonContext.Default.DevPlanResult, text =>
        {
            text.WriteLine($"Dry run: orvano dev {command} for the local stack {stack.Name} would:");
            foreach (var file in plan.Files)
            {
                text.WriteLine($"  write {file}");
            }

            foreach (var line in plan.Docker)
            {
                text.WriteLine($"  run {line}");
            }

            foreach (var step in plan.Steps)
            {
                text.WriteLine($"  {step}");
            }

            text.WriteLine("Nothing was written, started or removed.");
        });
    }
}
