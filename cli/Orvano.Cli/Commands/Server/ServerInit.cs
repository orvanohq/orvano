using System.CommandLine;
using System.Text;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// <c>orvano server init</c> (spec 0089): checks the machine, asks or reads the answers, writes <c>/opt/orvano</c>,
/// starts the stack, claims the instance and sets SMTP, in the order of AC-7 to AC-16. Every line it writes and every
/// error it throws pass the run's <see cref="Redactor"/> (AC-17).
/// </summary>
internal static class ServerInit
{
    public static async Task RunAsync(CliContext outer, ParseResult parse, ServerFlags flags, string dir, string? imageTag, CancellationToken cancellationToken)
    {
        var redactor = new Redactor();
        await using var output = redactor.Wrap(outer.Host.Out);
        await using var error = redactor.Wrap(outer.Host.Error);
        var context = new CliContext(outer.Host with { Out = output, Error = error }, parse);
        try
        {
            await RunAsync(context, flags, dir, imageTag, redactor, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            throw redactor.Clean(e);
        }
    }

    private static async Task RunAsync(CliContext context, ServerFlags flags, string dirFlag, string? imageTag, Redactor redactor, CancellationToken cancellationToken)
    {
        var host = context.Host;
        if (!Path.IsPathFullyQualified(dirFlag))
        {
            throw CliErrors.Usage($"--dir {dirFlag} is not an absolute path.", $"Pass a folder such as --dir {ServerFolder.DefaultDir}.");
        }

        var folder = new ServerFolder(host, Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirFlag)));
        var answers = new ServerAnswers(context, flags, redactor);
        answers.CheckFlags();
        var tagFlag = imageTag is null ? null : DevStack.NormalizeTag(imageTag)
            ?? throw CliErrors.Usage($"--image-tag {imageTag} is not an image tag.", "Pass a released version such as 0.3.0.");

        var fresh = !File.Exists(folder.EnvPath) && new FileInfo(folder.EnvPath).LinkTarget is null;
        var probe = new ServerProbe(context, folder);
        await probe.CheckAsync(fresh, cancellationToken).ConfigureAwait(false);

        // A folder of someone else's files is refused before any prompt, and before its mode or contents change.
        if (fresh && !folder.HoldsOnlyOwnFiles())
        {
            throw CliErrors.ServerDirNotEmpty(folder.Dir);
        }
        var warnings = probe.Warnings;
        foreach (var warning in warnings)
        {
            context.Output.Notice($"Warning: {warning}");
        }

        // The domain, and on a fresh install every answer, before anything is written (AC-8, AC-16).
        string? domain;
        string version;
        ServerAdmin? admin = null;
        ServerSmtp? smtp = null;
        if (fresh)
        {
            version = tagFlag ?? host.Version;
            if (version.Contains("-dev", StringComparison.Ordinal))
            {
                throw CliErrors.Usage($"This CLI is a development build ({version}), and no images are published for it.", "Pass a released version with --image-tag, such as --image-tag 0.3.0.");
            }

            if (context.DryRun)
            {
                domain = flags.Domain is { } given ? ServerAnswers.NormalizeDomain(given) : null;
            }
            else
            {
                domain = answers.Domain();
                admin = answers.Admin();
                smtp = answers.Smtp(domain);
                redactor.Add(smtp?.Password);
            }
        }
        else
        {
            // An upgrade that did not end owns the stack until it is finished or rolled back (spec 0095, AC-14).
            if (UpgradeFiles.ReadRecord(folder) is { Status: UpgradeStatuses.Running } upgrading)
            {
                throw UpgradeErrors.Blocked("upgrade_unfinished", $"the upgrade from {upgrading.FromVersion} to {upgrading.ToVersion} did not finish.",
                    $"Finish it with sudo orvano server upgrade (the CLI of version {upgrading.ToVersion}), or go back with sudo orvano server rollback.");
            }

            var env = ReadEnv(folder);
            foreach (var name in ServerEnv.Generated)
            {
                redactor.Add(env.GetValueOrDefault(name));
            }

            domain = env.GetValueOrDefault(ServerEnv.Domain) is { Length: > 0 } stored ? stored : ServerSetup.LocalHost;
            if (flags.Domain is { } given && ServerAnswers.NormalizeDomain(given) != domain)
            {
                throw CliErrors.ServerAlreadyInitialized(folder.Dir, domain);
            }

            version = env.GetValueOrDefault(ServerEnv.Version) is { Length: > 0 } storedVersion ? storedVersion : tagFlag ?? host.Version;
            if (tagFlag is not null && tagFlag != version)
            {
                warnings.Add($"{folder.EnvPath} pins version {version}, so --image-tag {tagFlag} is not used. Upgrades come with orvano server upgrade.");
            }
        }

        var stack = new ServerStack(context, folder, redactor);
        if (context.DryRun)
        {
            PrintPlan(context, folder, stack, fresh, domain, version, warnings);
            return;
        }

        await ServerHttps.ShowDnsAsync(context, domain!, warnings, cancellationToken).ConfigureAwait(false);
        var ipv6 = !fresh || await ServerIpv6.SupportedAsync(context, cancellationToken).ConfigureAwait(false);
        WriteFiles(context, folder, fresh, domain!, version, ipv6, redactor, warnings, out var held);
        using (held)
        {
            var stored = ReadEnv(folder);
            var setupToken = stored.GetValueOrDefault(ServerEnv.SetupToken);

            // Before the start, so Compose never makes the backup folder itself as root (spec 0092, AC-23).
            var backups = BackupFolder.Resolve(folder, stored);
            if (await BackupFolder.EnsureAsync(host, backups, cancellationToken).ConfigureAwait(false))
            {
                context.Output.Notice($"Made the backup folder {backups} (mode 0700, owner uid 1654).");
            }

            await stack.PullAsync(version, cancellationToken).ConfigureAwait(false);
            await stack.StartAsync(cancellationToken).ConfigureAwait(false);
            context.Output.Notice("Every service is healthy.");

            var address = await stack.OrvanoAddressAsync(cancellationToken).ConfigureAwait(false)
                ?? throw CliErrors.ServerUnreachable("orvano has no address on the Docker network edge that this command can read.", domain!, folder.Dir);
            var setup = new ServerSetup(context, address, redactor);
            if (!await setup.WaitReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                throw CliErrors.ServerUnreachable(
                    $"orvano did not answer at {setup.Url}/readyz within {ServerSetup.ReadyTimeout.TotalSeconds:0} seconds. Docker's networks may not be reachable from this shell (a remote DOCKER_HOST, or Docker Desktop).",
                    domain!, folder.Dir);
            }

            var claimed = false;
            var alreadyClaimed = await setup.IsClaimedAsync(cancellationToken).ConfigureAwait(false);
            var smtpResult = "unchanged";
            if (!alreadyClaimed)
            {
                if (string.IsNullOrEmpty(setupToken))
                {
                    throw CliErrors.ServerClaimNeedsToken(folder.Dir);
                }

                if (admin is null)
                {
                    context.Output.Notice("The instance is not claimed yet: the admin account comes next.");
                    admin = answers.Admin();
                    smtp = answers.Smtp(domain!);
                    redactor.Add(smtp?.Password);
                }

                claimed = await setup.ClaimAsync(setupToken, admin, answers, cancellationToken).ConfigureAwait(false);
                alreadyClaimed = !claimed;
                if (claimed)
                {
                    var csrf = await setup.WaitForAdminAsync(folder.Dir, cancellationToken).ConfigureAwait(false);
                    smtpResult = smtp is null ? "skipped"
                        : await setup.SmtpAsync(smtp, admin.Email, csrf, domain!, warnings, cancellationToken).ConfigureAwait(false);
                    await setup.SignOutAsync(csrf, warnings, cancellationToken).ConfigureAwait(false);
                }
            }

            var https = await ServerHttps.CheckAsync(host, domain!, cancellationToken).ConfigureAwait(false);
            if (https == "pending")
            {
                warnings.Add($"HTTPS for {domain} is not ready yet. Point the domain's DNS at this server with ports 80 and 443 open; Caddy keeps trying. A domain whose AAAA record points elsewhere fails Let's Encrypt's check.");
            }

            var result = new ServerInitResult(folder.Dir, domain!, $"https://{domain}/console/", version, claimed, alreadyClaimed, smtpResult, https, [.. warnings]);
            context.Output.Result(result, ServerJsonContext.Default.ServerInitResult, text => PrintSummary(text, result, admin?.Email));
        }
    }

    private static Dictionary<string, string> ReadEnv(ServerFolder folder)
    {
        try
        {
            return ServerEnv.Read(File.ReadAllText(folder.EnvPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.ServerNeedsRoot(folder.Dir);
        }
    }

    /// <summary>
    /// The folder, the lock and the files (AC-10, AC-16): <c>.env</c> once and first, then <c>compose.yaml</c> and
    /// <c>Caddyfile</c> on a fresh install or when one is missing.
    /// </summary>
    private static void WriteFiles(CliContext context, ServerFolder folder, bool fresh, string domain, string version, bool ipv6, Redactor redactor,
        List<string> warnings, out IDisposable held)
    {
        folder.EnsureFolder();
        held = folder.Lock();
        try
        {
            if (fresh)
            {
                // Another run wrote .env while this one asked its questions: run again, as a rerun.
                if (folder.HasEnv)
                {
                    throw CliErrors.ServerBusy(folder.Dir);
                }

                if (!folder.HoldsOnlyOwnFiles())
                {
                    throw CliErrors.ServerDirNotEmpty(folder.Dir);
                }

                var values = ServerEnv.NewSecrets();
                foreach (var secret in values.Values)
                {
                    redactor.Add(secret);
                }

                values[ServerEnv.Domain] = domain;
                values[ServerEnv.BackupPath] = Path.Combine(folder.Dir, ServerFolder.BackupsFolder);
                if (!ipv6)
                {
                    values[ServerEnv.Ipv6] = "false";
                }

                var env = ServerEnv.Build(Encoding.UTF8.GetString(ServerAssets.EnvExample), values, version, context.Host.Time.GetUtcNow());
                folder.RemoveOwnTemps();
                folder.Write(ServerFolder.EnvFile, Encoding.UTF8.GetBytes(env), ServerFolder.SecretMode);
                context.Output.Notice($"Wrote {folder.EnvPath} with new secrets (mode 0600). Back it up: it holds the master key.");
            }
            else
            {
                folder.RemoveOwnTemps();
            }

            var wrote = false;
            foreach (var (name, bytes) in new[] { (ServerFolder.ComposeFile, ServerAssets.Compose), (ServerFolder.CaddyFile, ServerAssets.Caddyfile) })
            {
                var path = Path.Combine(folder.Dir, name);
                if (fresh || !File.Exists(path))
                {
                    folder.Write(name, bytes, ServerFolder.SharedMode);
                    wrote = true;
                }
                else if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    warnings.Add($"{path} differs from the one this CLI carries; it is left as it is. Upgrades come with orvano server upgrade.");
                }
            }

            // The release record (spec 0095, AC-15), so a later upgrade can tell a local change.
            if (wrote || UpgradeFiles.ReadRelease(folder) is null)
            {
                UpgradeFiles.WriteRelease(folder, version);
            }
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private static void PrintPlan(CliContext context, ServerFolder folder, ServerStack stack, bool fresh, string? domain, string version, List<string> warnings)
    {
        static string Mode(UnixFileMode mode) => Convert.ToString((int)mode, 8).PadLeft(4, '0');
        string FileAction(string path) => fresh ? "create" : File.Exists(path) ? "keep" : "create";
        var files = new List<ServerPlanFile>
        {
            new(folder.Dir, Mode(ServerFolder.FolderMode), folder.Exists ? "keep" : "create"),
            new(folder.EnvPath, Mode(ServerFolder.SecretMode), fresh ? "create" : "keep"),
            new(folder.ComposePath, Mode(ServerFolder.SharedMode), FileAction(folder.ComposePath)),
            new(folder.CaddyPath, Mode(ServerFolder.SharedMode), FileAction(folder.CaddyPath)),
        };
        var backups = fresh ? Path.Combine(folder.Dir, ServerFolder.BackupsFolder) : BackupFolder.Resolve(folder, ReadEnv(folder));
        files.Add(new(backups, Mode(ServerFolder.FolderMode), Directory.Exists(backups) ? "keep" : "create"));
        IReadOnlyList<string> generated = fresh ? [.. ServerEnv.Generated] : [];
        IReadOnlyList<string> commands =
        [
            $"docker {string.Join(' ', stack.PullArguments)}",
            $"docker {string.Join(' ', stack.UpArguments)}",
        ];
        IReadOnlyList<string> steps =
        [
            .. fresh ? [$"make and remove the Docker network {ServerIpv6.Network} to see whether Docker has IPv6; if not, set {ServerEnv.Ipv6}=false in .env"] : Array.Empty<string>(),
            $"make the backup folder's owner uid {BackupFolder.Owner} (chown {BackupFolder.Owner} {backups})",
            "wait until caddy, docker-guard, docker-socket-proxy, orvano, orvano-executor and postgres are healthy (up to 600 seconds)",
            "read GET /v1/setup on orvano's own address; when it is not claimed, claim it with the admin you give and the setup token in .env",
            "save SMTP and send a test email to the admin, unless you skip SMTP",
            "sign the setup session out, then check HTTPS through Caddy",
        ];
        var plan = new ServerPlanResult(true, folder.Dir, domain, version, files, generated, commands, steps, [.. warnings]);
        context.Output.Result(plan, ServerJsonContext.Default.ServerPlanResult, text =>
        {
            text.WriteLine($"Dry run: nothing was changed. orvano server init would set up {folder.Dir} for {domain ?? "the domain you give"}, version {version}.");
            text.WriteLine("Files:");
            foreach (var file in files)
            {
                text.WriteLine($"  {file.Action,-6} {file.Mode} {file.Path}");
            }

            if (generated.Count > 0)
            {
                text.WriteLine($"New secrets in .env: {string.Join(", ", generated)}.");
            }

            text.WriteLine("Commands:");
            foreach (var command in commands)
            {
                text.WriteLine($"  {command}");
            }

            text.WriteLine("Then:");
            foreach (var step in steps)
            {
                text.WriteLine($"  {step}");
            }

            foreach (var warning in warnings)
            {
                text.WriteLine($"Warning: {warning}");
            }
        });
    }

    private static void PrintSummary(TextWriter text, ServerInitResult result, string? adminEmail)
    {
        text.WriteLine(result.AlreadyClaimed ? $"Orvano is running at {result.Url} (already set up)." : $"Orvano is running at {result.Url}");
        text.WriteLine($"  Folder:  {result.Dir}");
        text.WriteLine($"  Version: {result.Version}");
        text.WriteLine($"  SMTP:    {result.Smtp}");
        text.WriteLine($"  HTTPS:   {result.Https}");
        if (result.Warnings.Count > 0)
        {
            text.WriteLine("Warnings:");
            foreach (var warning in result.Warnings)
            {
                text.WriteLine($"  - {warning}");
            }
        }

        text.WriteLine("Next steps:");
        text.WriteLine(result.Claimed && adminEmail is not null ? $"  - Sign in at {result.Url} as {adminEmail}." : $"  - Sign in at {result.Url}.");
        text.WriteLine($"  - From your own machine: orvano login --url https://{result.Domain}");
        if (result.Domain != ServerSetup.LocalHost)
        {
            text.WriteLine($"  - For sites, add the DNS record *.sites.{result.Domain} pointing at this server.");
        }

        text.WriteLine($"Back up {Path.Combine(result.Dir, ServerFolder.EnvFile)} somewhere safe: it holds the master key, and without it the stored secrets cannot be read.");
    }
}
