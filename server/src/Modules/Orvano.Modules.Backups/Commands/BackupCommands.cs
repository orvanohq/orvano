using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Restore;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Commands;

/// <summary>
/// The commands inside the image (spec 0092, AC-14): <c>backup create [--kind manual|pre_restore|pre_upgrade]</c>,
/// <c>backup list [--source &lt;dir&gt;]</c>, <c>backup verify &lt;id&gt; [--source &lt;dir&gt;]</c>,
/// <c>backup restore &lt;id&gt; [--source &lt;dir&gt;] [--into-empty] [--skip-safety-backup]</c> and <c>backup restore --abandon</c>. The host
/// builds every service and starts none, then runs one. Each prints JSON lines: <c>{"stage":…}</c> while it works, then
/// <c>{"result":{…}}</c> or <c>{"error":{"reason","message","safety_backup_id"}}</c>, never a secret, a path of a secret or
/// a tool's output. Exit codes: <c>0</c> done, <c>1</c> failed, <c>2</c> bad input. <c>--json</c> is accepted and changes
/// nothing.
/// </summary>
public static class BackupCommands
{
    public const int Done = 0;
    public const int Failed = 1;
    public const int BadInput = 2;

    private const string Usage = """
        Usage:
          backup create [--kind manual|pre_restore|pre_upgrade]
          backup list [--source <dir>]
          backup verify <bkp_id> [--source <dir>]
          backup restore <bkp_id> [--source <dir>] [--into-empty] [--skip-safety-backup]
          backup restore --abandon
        """;

    /// <summary>Whether the arguments ask for a backup command.</summary>
    public static bool IsRequested(string[] args) => args is ["backup", ..] || InstanceCommands.IsRequested(args);

    /// <summary>
    /// The line <c>orvano</c> prints, and so refuses to start, while a restore marker exists (spec 0092, AC-15), or
    /// <see langword="null"/>. Read from the <c>Backups</c> settings before any host starts.
    /// </summary>
    public static string? RestoreUnfinished(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var settings = new BackupsOptions();
        configuration.GetSection(BackupsOptions.Section).Bind(settings);
        return Path.IsPathRooted(settings.LocalPath) && File.Exists(RestoreMarker.PathIn(settings.WorkPath)) ? RestoreMarker.StartRefusal : null;
    }

    /// <summary>Runs the command with the built host's services; starts none of its hosted services.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var lines = new JsonLines(output);
        if (InstanceCommands.IsRequested(args))
        {
            await using var instanceScope = services.CreateAsyncScope();
            instanceScope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            return await InstanceCommands.RunAsync(instanceScope.ServiceProvider, args, lines, cancellationToken).ConfigureAwait(false);
        }

        if (!Parse(args, out var command))
        {
            await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
            lines.Error("bad_input", "Unknown command or option. " + Usage.ReplaceLineEndings(" "), null);
            return BadInput;
        }

        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var provider = scope.ServiceProvider;
        try
        {
            switch (command.Verb)
            {
                case "create":
                    return await CreateAsync(provider, command, lines, cancellationToken).ConfigureAwait(false);
                case "list":
                    return await ListAsync(provider, command, lines, cancellationToken).ConfigureAwait(false);
                case "verify":
                    return await VerifyAsync(provider, command, lines, cancellationToken).ConfigureAwait(false);
                default:
                    return await RestoreAsync(provider, command, lines, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RestoreException exception)
        {
            lines.Error(exception.Reason, exception.Message, exception.SafetyBackupId);
            return Failed;
        }
        catch (BackupTargetException exception)
        {
            lines.Error(exception.Reason, exception.Message, null);
            return Failed;
        }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or InvalidOperationException { InnerException: NpgsqlException })
        {
            lines.Error("database_unreachable", "Could not reach the database. Make sure the postgres service is up.", null);
            return Failed;
        }
    }

    private static async Task<int> CreateAsync(IServiceProvider provider, Command command, JsonLines lines, CancellationToken cancellationToken)
    {
        var database = provider.GetRequiredService<NpgsqlDataSource>();
        var held = await BackupLocks.WaitForRunAsync(database, provider.GetRequiredService<TimeProvider>(), cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            lines.Error(RestoreReasons.InProgress, "A backup or restore is running. Try again when it ends.", null);
            return Failed;
        }

        await using (held.ConfigureAwait(false))
        {
            lines.Stage("backup");
            var runner = provider.GetRequiredService<BackupRunner>();

            // A run a crash left behind (a killed upgrade, say) ends as failed first, as the backup job does.
            await BackupCleanup.FailInterruptedAsync(database, runner, except: null, cancellationToken).ConfigureAwait(false);
            var outcome = await runner.RunAsync(new BackupRequest(BackupId.New(), command.Kind, null, Queued: false, RequestedBy.Cli), cancellationToken).ConfigureAwait(false);
            var run = outcome.Run!;
            if (!outcome.Succeeded)
            {
                lines.Error(run.FailureReason ?? FailureReasons.Internal, $"Backup {run.Id} failed: {run.FailureReason}.", null);
                return Failed;
            }

            lines.Result(writer =>
            {
                writer.WriteString("backup_id", run.Id.ToString());
                writer.WriteString("status", run.Status);
                writer.WriteNumber("total_bytes", run.TotalBytes ?? 0);
                if (run.ExpiresAt is { } expires)
                {
                    writer.WriteString("expires_at", expires);
                }
                else
                {
                    writer.WriteNull("expires_at");
                }
            });
            return Done;
        }
    }

    private static async Task<int> ListAsync(IServiceProvider provider, Command command, JsonLines lines, CancellationToken cancellationToken)
    {
        var verifier = provider.GetRequiredService<BackupVerifier>();
        var manifests = await BackupTargetReads.ManifestsAsync(Source(provider, command), cancellationToken).ConfigureAwait(false);
        lines.Result(writer =>
        {
            writer.WriteStartArray("backups");
            foreach (var manifest in manifests)
            {
                var reason = manifest.IsInstance ? verifier.QuickReason(manifest) : RestoreReasons.NotInstance;
                writer.WriteStartObject();
                writer.WriteString("id", manifest.Id.ToString());
                writer.WriteString("kind", manifest.Kind);
                writer.WriteString("created_at", manifest.CreatedAt);
                writer.WriteString("orvano_version", manifest.OrvanoVersion);
                writer.WriteNumber("total_bytes", manifest.Files.Sum(f => f.Bytes));
                writer.WriteBoolean("usable", reason is null);
                if (reason is null)
                {
                    writer.WriteNull("reason");
                }
                else
                {
                    writer.WriteString("reason", reason);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
        return Done;
    }

    private static async Task<int> VerifyAsync(IServiceProvider provider, Command command, JsonLines lines, CancellationToken cancellationToken)
    {
        lines.Stage("verify");
        using var verified = await provider.GetRequiredService<BackupVerifier>().VerifyAsync(Source(provider, command), command.Id!.Value, cancellationToken).ConfigureAwait(false);
        var manifest = verified.Manifest;
        lines.Result(writer =>
        {
            writer.WriteString("backup_id", manifest.Id.ToString());
            writer.WriteString("kind", manifest.Kind);
            writer.WriteString("created_at", manifest.CreatedAt);
            writer.WriteString("orvano_version", manifest.OrvanoVersion);
            writer.WriteNumber("total_bytes", manifest.Files.Sum(f => f.Bytes));
        });
        return Done;
    }

    private static async Task<int> RestoreAsync(IServiceProvider provider, Command command, JsonLines lines, CancellationToken cancellationToken)
    {
        var settings = provider.GetRequiredService<IOptions<BackupsOptions>>().Value;
        if (command.Abandon)
        {
            RestoreMarker.Delete(settings.WorkPath);
            lines.Result(writer => writer.WriteBoolean("abandoned", true));
            return Done;
        }

        var restore = provider.GetRequiredService<InstanceRestore>();
        var result = await restore.RunAsync(Source(provider, command), command.Id!.Value, command.IntoEmpty, command.SkipSafetyBackup, lines.Stage, cancellationToken).ConfigureAwait(false);
        lines.Result(writer =>
        {
            writer.WriteString("backup_id", result.BackupId.ToString());
            if (result.SafetyBackupId is { } safety)
            {
                writer.WriteString("safety_backup_id", safety.ToString());
            }
            else
            {
                writer.WriteNull("safety_backup_id");
            }

            writer.WriteString("backup_version", result.BackupVersion);
            writer.WriteString("orvano_version", result.OrvanoVersion);
        });
        return Done;
    }

    private static IBackupTarget Source(IServiceProvider provider, Command command) =>
        command.Source is { } folder ? new LocalTarget(folder) : provider.GetRequiredService<IBackupTarget>();

    private static bool Parse(string[] args, out Command command)
    {
        command = new Command("", null, null, BackupKinds.Manual, false, false, false);
        if (args.Length < 2 || args[1] is not ("create" or "list" or "verify" or "restore"))
        {
            return false;
        }

        var verb = args[1];
        BackupId? id = null;
        string? source = null;
        var kind = BackupKinds.Manual;
        bool intoEmpty = false, abandon = false, skipSafety = false;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json":
                    break;
                case "--source" when i + 1 < args.Length && verb is "list" or "verify" or "restore" && Path.IsPathRooted(args[i + 1]):
                    source = args[++i];
                    break;
                case "--kind" when i + 1 < args.Length && verb == "create" && args[i + 1] is BackupKinds.Manual or BackupKinds.PreRestore or BackupKinds.PreUpgrade:
                    kind = args[++i];
                    break;
                case "--into-empty" when verb == "restore":
                    intoEmpty = true;
                    break;
                case "--abandon" when verb == "restore":
                    abandon = true;
                    break;
                case "--skip-safety-backup" when verb == "restore":
                    skipSafety = true;
                    break;
                default:
                    if (id is null && verb is "verify" or "restore" && BackupId.TryParse(args[i], null, out var parsed))
                    {
                        id = parsed;
                        break;
                    }

                    return false;
            }
        }

        if (verb is "verify" && id is null || verb is "restore" && ((id is null) != abandon || abandon && skipSafety))
        {
            return false;
        }

        command = new Command(verb, id, source, kind, intoEmpty, abandon, skipSafety);
        return true;
    }

    private sealed record Command(string Verb, BackupId? Id, string? Source, string Kind, bool IntoEmpty, bool Abandon, bool SkipSafetyBackup);

    /// <summary>Writes one JSON object per line and flushes it at once, so the CLI can stream progress.</summary>
    internal sealed class JsonLines(TextWriter output)
    {
        public void Stage(string name) => Write(writer => writer.WriteString("stage", name));

        public void Result(Action<Utf8JsonWriter> body) => Write(writer =>
        {
            writer.WriteStartObject("result");
            body(writer);
            writer.WriteEndObject();
        });

        public void Error(string reason, string message, BackupId? safety) => Write(writer =>
        {
            writer.WriteStartObject("error");
            writer.WriteString("reason", reason);
            writer.WriteString("message", message);
            if (safety is { } id)
            {
                writer.WriteString("safety_backup_id", id.ToString());
            }
            else
            {
                writer.WriteNull("safety_backup_id");
            }

            writer.WriteEndObject();
        });

        private void Write(Action<Utf8JsonWriter> body)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                body(writer);
                writer.WriteEndObject();
            }

            output.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
            output.Flush();
        }
    }
}
