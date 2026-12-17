using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Restore;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Versions;

namespace Orvano.Modules.Backups.Commands;

/// <summary>The upgrade rules an image carries (spec 0095, AC-8).</summary>
public static class UpgradeRules
{
    /// <summary>
    /// The oldest version this image takes a database from directly; <c>0.0.0</c> means no floor. A release raises it when
    /// it cannot migrate from older versions in one step, and <c>orvano server upgrade</c> refuses an older current version.
    /// </summary>
    public const string MinimumFrom = "0.0.0";
}

/// <summary>
/// The upgrade's commands inside the image (spec 0095, AC-6 and AC-8): <c>instance status [--json]</c> reads the facts an
/// upgrade checks, changing nothing; <c>instance migrate --from &lt;version&gt; --backup &lt;bkp_id&gt; [--json]</c> runs
/// the database startup steps once under the run lock and writes <c>instance.upgraded</c>. Dispatched like spec 0092's
/// <c>backup</c> commands: every service built, none started, JSON lines on stdout.
/// </summary>
internal static class InstanceCommands
{
    private const string Usage = """
        Usage:
          instance status [--json]
          instance migrate --from <version> --backup <bkp_id> [--json]
        """;

    public static bool IsRequested(string[] args) => args is ["instance", ..];

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, BackupCommands.JsonLines lines, CancellationToken cancellationToken)
    {
        switch (args)
        {
            case ["instance", "status", .. var rest] when rest.All(a => a == "--json"):
                return await StatusAsync(services, lines, cancellationToken).ConfigureAwait(false);
            case ["instance", "migrate", ..] when ParseMigrate(args) is { } migrate:
                return await MigrateAsync(services, migrate.From, migrate.Backup, lines, cancellationToken).ConfigureAwait(false);
            default:
                await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
                lines.Error("bad_input", "Unknown command or option. " + Usage.ReplaceLineEndings(" "), null);
                return BackupCommands.BadInput;
        }
    }

    private static (ReleaseVersion From, BackupId Backup)? ParseMigrate(string[] args)
    {
        ReleaseVersion? from = null;
        BackupId? backup = null;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json":
                    break;
                case "--from" when i + 1 < args.Length && ReleaseVersion.TryParse(args[i + 1], out var version):
                    from = version;
                    i++;
                    break;
                case "--backup" when i + 1 < args.Length && BackupId.TryParse(args[i + 1], null, out var id):
                    backup = id;
                    i++;
                    break;
                default:
                    return null;
            }
        }

        return from is not null && backup is { } found ? (from, found) : null;
    }

    // ---- instance status --------------------------------------------------------------------------------------------

    private static async Task<int> StatusAsync(IServiceProvider provider, BackupCommands.JsonLines lines, CancellationToken cancellationToken)
    {
        var settings = provider.GetRequiredService<IOptions<BackupsOptions>>().Value;
        var startup = provider.GetRequiredService<DatabaseStartup>();
        var database = provider.GetRequiredService<NpgsqlDataSource>();

        string? serverVersion = null;
        long? databaseBytes = null;
        MigrationPathResult? path = null;
        bool? claimed = null;
        BackupFacts? backups = null;
        try
        {
            (serverVersion, databaseBytes) = await startup.DescribeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            // Unreachable (down, refused, a wrong password, no such database): the other facts stay unknown.
        }

        if (serverVersion is not null)
        {
            path = await startup.ReadMigrationPathAsync(cancellationToken).ConfigureAwait(false);
            claimed = await ClaimedAsync(provider, cancellationToken).ConfigureAwait(false);
            backups = await BackupFactsAsync(database, cancellationToken).ConfigureAwait(false);
        }

        var disk = Disk(settings, backups?.NewestTotalBytes ?? databaseBytes);
        lines.Result(writer =>
        {
            writer.WriteString("orvano_version", OrvanoVersion.Current);
            writer.WriteString("minimum_upgrade_from", UpgradeRules.MinimumFrom);
            writer.WriteStartObject("database");
            writer.WriteBoolean("reachable", serverVersion is not null);
            WriteOrNull(writer, "server_version", serverVersion);
            writer.WriteEndObject();
            WriteMigrations(writer, path);
            if (claimed is { } isClaimed)
            {
                writer.WriteBoolean("claimed", isClaimed);
            }
            else
            {
                writer.WriteNull("claimed");
            }

            writer.WriteBoolean("restore_unfinished", File.Exists(RestoreMarker.PathIn(settings.WorkPath)));
            if (backups is null)
            {
                writer.WriteNull("backups");
            }
            else
            {
                writer.WriteStartObject("backups");
                writer.WriteBoolean("enabled", settings.Enabled);
                writer.WriteBoolean("running", backups.Running);
                WriteRun(writer, "last_succeeded", backups.LastSucceeded);
                WriteRun(writer, "last_failed", backups.LastFailed);
                writer.WriteEndObject();
            }

            writer.WriteStartObject("disk");
            WriteNumberOrNull(writer, "work_free_bytes", disk.WorkFree);
            writer.WriteNumber("work_needed_bytes", InstanceRestore.WorkHeadroom);
            WriteNumberOrNull(writer, "target_free_bytes", disk.TargetFree);
            WriteNumberOrNull(writer, "estimate_bytes", disk.Estimate);
            writer.WriteEndObject();
        });
        return BackupCommands.Done;
    }

    private sealed record BackupFacts(bool Running, BackupRun? LastSucceeded, BackupRun? LastFailed, long? NewestTotalBytes);

    private static async Task<BackupFacts?> BackupFactsAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        try
        {
            // Running means a live backup or restore holds the run lock now; a row a crash left running does not count (backup create ends it).
            var running = true;
            if (await BackupLocks.TryTakeRunAsync(database, cancellationToken).ConfigureAwait(false) is { } held)
            {
                running = false;
                await held.DisposeAsync().ConfigureAwait(false);
            }

            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var succeeded = await RunStore.NewestInstanceAsync(connection, RunStatuses.Succeeded, cancellationToken).ConfigureAwait(false);
            var failed = await RunStore.NewestInstanceAsync(connection, RunStatuses.Failed, cancellationToken).ConfigureAwait(false);
            return new BackupFacts(running, succeeded, failed, succeeded?.TotalBytes);
        }
        catch (PostgresException exception) when (IsSchemaMismatch(exception))
        {
            // A database an older or newer version migrated may not have these tables or columns yet: unknown, not fatal.
            return null;
        }
    }

    private static async Task<bool?> ClaimedAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IOrganizationDirectory>().GetAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (PostgresException exception) when (IsSchemaMismatch(exception))
        {
            return null;
        }
    }

    private static (long? WorkFree, long? TargetFree, long? Estimate) Disk(BackupsOptions settings, long? estimate) =>
        (FreeBytes(settings.WorkPath), settings.UsesS3 ? null : FreeBytes(settings.LocalPath), settings.UsesS3 ? null : estimate);

    /// <summary>The free bytes on the drive holding <paramref name="path"/> or its nearest existing parent, or null.</summary>
    private static long? FreeBytes(string path)
    {
        try
        {
            var current = Path.GetFullPath(path);
            while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
            {
                current = parent;
            }

            return new DriveInfo(current).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- instance migrate -------------------------------------------------------------------------------------------

    private static async Task<int> MigrateAsync(IServiceProvider provider, ReleaseVersion from, BackupId backup, BackupCommands.JsonLines lines, CancellationToken cancellationToken)
    {
        var settings = provider.GetRequiredService<IOptions<BackupsOptions>>().Value;
        if (File.Exists(RestoreMarker.PathIn(settings.WorkPath)))
        {
            lines.Error("restore_unfinished", "A restore did not finish, so this server is not migrated. Run orvano server restore again. Nothing was changed.", null);
            return BackupCommands.Failed;
        }

        var database = provider.GetRequiredService<NpgsqlDataSource>();
        var startup = provider.GetRequiredService<DatabaseStartup>();
        lines.Stage("lock");
        var held = await BackupLocks.WaitForRunAsync(database, provider.GetRequiredService<TimeProvider>(), cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            lines.Error("backup_running", "A backup or restore kept running for 10 minutes. Try again when it ends. Nothing was changed.", null);
            return BackupCommands.Failed;
        }

        await using (held.ConfigureAwait(false))
        {
            lines.Stage("migrate");
            MigrationPathResult before;
            try
            {
                before = await startup.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MigrationPathException exception)
            {
                lines.Error(exception.Path?.State ?? MigrationStates.BaselineChanged, exception.Message + " Nothing was changed.", null);
                return BackupCommands.Failed;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var state = exception is PostgresException postgres ? $" (SQL state {postgres.SqlState})" : "";
                lines.Error("migration_failed", $"The migrations stopped with {exception.GetType().Name}{state}. Roll back with orvano server rollback.", null);
                return BackupCommands.Failed;
            }

            var after = await startup.ReadMigrationPathAsync(cancellationToken).ConfigureAwait(false);
            var applied = Math.Max(0, before.PendingCount - after.PendingCount);
            lines.Stage("record");
            await RecordAsync(provider, from, backup, applied, cancellationToken).ConfigureAwait(false);
            lines.Result(writer =>
            {
                writer.WriteNumber("migrations_applied", applied);
                writer.WriteString("state", after.State);
                writer.WriteStartArray("schemas");
                foreach (var (schema, beforeSchema) in after.Schemas.Zip(before.Schemas))
                {
                    writer.WriteStartObject();
                    writer.WriteString("schema", schema.Schema);
                    writer.WriteNumber("applied", Math.Max(0, beforeSchema.Pending.Count - schema.Pending.Count));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            });
            return BackupCommands.Done;
        }
    }

    private static async Task RecordAsync(IServiceProvider provider, ReleaseVersion from, BackupId backup, int applied, CancellationToken cancellationToken)
    {
        var outbox = provider.GetRequiredService<IOutboxWriter>();
        var audit = provider.GetRequiredService<IAuditWriter>();
        var committer = provider.GetRequiredService<ChangeCommitter>();
        var database = provider.GetRequiredService<NpgsqlDataSource>();
        var now = provider.GetRequiredService<TimeProvider>().GetUtcNow();
        var payload = new InstanceUpgraded(from.ToString(), OrvanoVersion.Current, backup, applied);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, InstanceUpgraded.Definition, null, null, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(InstanceUpgraded.Type, "backup", backup.ToString(),
            AuditDiff.Of(null, [("from_version", payload.FromVersion), ("to_version", payload.ToVersion), ("migrations_applied", applied)]),
            null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private static void WriteMigrations(Utf8JsonWriter writer, MigrationPathResult? path)
    {
        if (path is null)
        {
            writer.WriteNull("migrations");
            return;
        }

        writer.WriteStartObject("migrations");
        writer.WriteString("state", path.State);
        writer.WriteStartArray("schemas");
        foreach (var schema in path.Schemas)
        {
            writer.WriteStartObject();
            writer.WriteString("schema", schema.Schema);
            writer.WriteNumber("applied", schema.Applied);
            writer.WriteNumber("pending", schema.Pending.Count);
            writer.WriteNumber("unknown", schema.Unknown.Count);
            writer.WriteStartArray("unknown_ids");
            foreach (var id in schema.Unknown)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteRun(Utf8JsonWriter writer, string name, BackupRun? run)
    {
        if (run is null)
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteString("id", run.Id.ToString());
        writer.WriteString("kind", run.Kind);
        if (run.FinishedAt is { } finished)
        {
            writer.WriteString("finished_at", finished);
        }
        else
        {
            writer.WriteNull("finished_at");
        }

        writer.WriteEndObject();
    }

    private static void WriteOrNull(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteNumberOrNull(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static bool IsSchemaMismatch(PostgresException exception) =>
        exception.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InvalidSchemaName
            or PostgresErrorCodes.UndefinedFunction;
}
