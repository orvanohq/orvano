using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Restore;

/// <summary>What an instance restore answers at its end.</summary>
internal sealed record RestoreResult(BackupId BackupId, BackupId? SafetyBackupId, string BackupVersion, string OrvanoVersion);

/// <summary>
/// The instance restore inside the image (spec 0092, AC-15), run by <c>backup restore</c> with the <c>orvano</c> service
/// stopped. It verifies, checks free space, writes the marker, takes the safety backup, drops and creates the database,
/// makes the roles, restores the dump, repairs the projects, puts the three folders back, runs the store check, records
/// the backups on the target and writes <c>instance.restored</c>, then deletes the marker. Every step from the database
/// on is safe to run again from the start.
/// </summary>
internal sealed partial class InstanceRestore(
    IOptions<BackupsOptions> options,
    IBackupTarget target,
    BackupVerifier verifier,
    BackupDatabase platform,
    DatabaseStartup startup,
    IServiceScopeFactory scopes,
    NpgsqlDataSource database,
    IEnumerable<IBackedUpRoot> roots,
    TimeProvider time,
    ILogger<InstanceRestore> logger)
{
    /// <summary>The free space a restore needs in the work folder (spec 0092), which <c>instance status</c> reports.</summary>
    internal const long WorkHeadroom = 1L << 30;

    public async Task<RestoreResult> RunAsync(IBackupTarget source, BackupId id, bool intoEmpty, bool skipSafetyBackup, Action<string> stage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stage);
        var settings = options.Value;
        var work = settings.WorkPath;

        stage("verify");
        using var verified = await verifier.VerifyAsync(source, id, cancellationToken).ConfigureAwait(false);
        var manifest = verified.Manifest;
        if (!manifest.IsInstance)
        {
            throw new RestoreException(RestoreReasons.NotInstance, $"Backup {id} holds one project's tables. Restore it with orvano db restore.");
        }

        // The migration path rule (spec 0095, AC-7): never restore a database this image could not run.
        var path = MigrationPath.ClassifyNewest(startup.KnownMigrations(), manifest.Migrations.ToDictionary(m => m.Schema, m => m.Migration, StringComparer.Ordinal));
        if (!path.CanMigrate)
        {
            throw new RestoreException(RestoreReasons.MigrationsIncompatible, $"Backup {id} cannot be restored by this version: {MigrationPathException.Describe(path)} Nothing was changed.");
        }

        // The automatic rollback of an upgrade (spec 0095, AC-10): the pre_upgrade backup is itself the safety copy.
        if (skipSafetyBackup && manifest.Kind != BackupKinds.PreUpgrade)
        {
            throw new RestoreException(RestoreReasons.BadInput, $"--skip-safety-backup is only for a pre_upgrade backup, and {id} is a {manifest.Kind} backup. Nothing was changed.");
        }

        stage("space");
        CheckSpace(manifest, work);

        // A rerun skips the safety backup only when the run before reached the database; one that stopped during the
        // safety backup changed nothing, so this run starts over.
        var marker = RestoreMarker.Read(work);
        var firstRun = marker is not { DatabaseChanging: true };
        var safety = firstRun ? null : marker!.SafetyBackupId;
        if (firstRun && !skipSafetyBackup)
        {
            new RestoreMarker(id, time.GetUtcNow(), null, DatabaseChanging: false).Write(work);
            stage("safety_backup");
            safety = await SafetyBackupAsync(work, cancellationToken).ConfigureAwait(false);
        }

        new RestoreMarker(id, time.GetUtcNow(), safety, DatabaseChanging: true).Write(work);

        stage("database");
        await RecreateAsync(intoEmpty, firstRun, work, safety, cancellationToken).ConfigureAwait(false);
        LogStep(logger, id, "database");

        try
        {
            stage("roles");
            await platform.EnsureAppLoginAsync(cancellationToken).ConfigureAwait(false);
            await InScopeAsync<IProjectRoles>(roles => roles.EnsureRolesAsync([.. manifest.Projects.Select(p => p.Id)], cancellationToken)).ConfigureAwait(false);

            stage("restore_dump");
            await RestoreDumpAsync(source, verified, cancellationToken).ConfigureAwait(false);
            await InScopeAsync<IProjectRoles>(roles => roles.RepairAllAsync(cancellationToken)).ConfigureAwait(false);
            await InScopeAsync<IDatabaseRepair>(databases => databases.RepairAllAsync(cancellationToken)).ConfigureAwait(false);

            // The newer migrations, if any, run at the next start, not here: startup's tasks follow its migrations, and storage's
            // refuses a store that misses the newest files' bytes, which only the next stage brings back.
            stage("files");
            await RestoreFilesAsync(source, verified, cancellationToken).ConfigureAwait(false);

            stage("store_check");
            string? mismatch = null;
            await InScopeAsync<IStoreCheck>(async check => mismatch = await check.CheckAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            if (mismatch is not null)
            {
                throw new RestoreException(RestoreReasons.StoreMismatch, mismatch, safety);
            }

            stage("reconcile");
            await ReconcileAsync(manifest, safety, cancellationToken).ConfigureAwait(false);
        }
        catch (RestoreException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(logger, id, exception.GetType().Name);
            throw new RestoreException(RestoreReasons.RestoreFailed,
                $"The restore of {id} stopped: {Describe(exception)} Run the same restore again to finish it.", safety, exception);
        }

        RestoreMarker.Delete(work);
        stage("done");
        LogRestored(logger, id, safety);
        return new RestoreResult(id, safety, manifest.OrvanoVersion, OrvanoVersion.Current);
    }

    private void CheckSpace(BackupManifest manifest, string work)
    {
        Directory.CreateDirectory(work);
        if (FreeBytes(work) is { } free && free < WorkHeadroom)
        {
            throw new RestoreException(RestoreReasons.OutOfSpace,
                $"The backup work folder has {Sizes(free)} free; the restore needs {Sizes(WorkHeadroom)} there. Nothing was changed.");
        }

        foreach (var root in roots)
        {
            var archive = manifest.Files.FirstOrDefault(f => f.Role == root.Role);
            Directory.CreateDirectory(root.Path);
            if (archive is not null && FreeBytes(root.Path) is { } rootFree && rootFree < archive.Bytes)
            {
                throw new RestoreException(RestoreReasons.OutOfSpace,
                    $"The {root.Role} folder has {Sizes(rootFree)} free; its archive needs {Sizes(archive.Bytes)}. Nothing was changed.");
            }
        }
    }

    private async Task<BackupId?> SafetyBackupAsync(string work, CancellationToken cancellationToken)
    {
        if (!await HoldsClaimedInstanceAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var held = await BackupLocks.WaitForRunAsync(database, time, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            RestoreMarker.Delete(work);
            throw new RestoreException(RestoreReasons.InProgress, "A backup or restore is running. Try again when it ends. Nothing was changed.");
        }

        await using (held.ConfigureAwait(false))
        {
            var runner = scope.ServiceProvider.GetRequiredService<BackupRunner>();
            var outcome = await runner.RunAsync(new BackupRequest(BackupId.New(), BackupKinds.PreRestore, null, Queued: false, RequestedBy.Cli), cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                RestoreMarker.Delete(work);
                throw new RestoreException(outcome.Run?.FailureReason ?? RestoreReasons.RestoreFailed,
                    $"The safety backup of this server failed ({outcome.Run?.FailureReason}), so nothing was changed.");
            }

            return outcome.Run!.Id;
        }
    }

    private async Task<bool> HoldsClaimedInstanceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IInstanceClaim>().GetAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName
            or PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification)
        {
            return false;
        }
    }

    private async Task RecreateAsync(bool intoEmpty, bool firstRun, string work, BackupId? safety, CancellationToken cancellationToken)
    {
        if (intoEmpty)
        {
            if (await platform.IsEmptyAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (!firstRun)
            {
                throw new RestoreException(RestoreReasons.NotEmpty,
                    $"A restore into {platform.DatabaseName} did not finish. Empty that database by hand (drop and create it), then run the same restore again, or give the restore up with orvano server restore --abandon.", safety);
            }

            RestoreMarker.Delete(work);
            throw new RestoreException(RestoreReasons.NotEmpty, $"The database {platform.DatabaseName} holds tables, so --into-empty will not restore into it. Nothing was changed.");
        }

        try
        {
            await platform.RecreateAsync(options.Value.MaintenanceDatabase, cancellationToken).ConfigureAwait(false);
        }
        catch (RestorePrivilegesException exception)
        {
            if (firstRun)
            {
                RestoreMarker.Delete(work);
            }

            throw new RestoreException(RestoreReasons.Privileges,
                $"{exception.Message} Give it that right, or create an empty database yourself and run the restore with --into-empty. Nothing was changed.", firstRun ? null : safety);
        }
    }

    // The dump is decrypted straight into pg_restore's standard input: no plaintext copy of the database touches the disk.
    private async Task RestoreDumpAsync(IBackupTarget source, VerifiedBackup verified, CancellationToken cancellationToken)
    {
        var file = verified.Manifest.Database ?? throw new RestoreException(RestoreReasons.VerifyFailed, $"Backup {verified.Manifest.Id} holds no database dump.");
        var exit = await platform.RestoreDumpAsync(options.Value.PgToolsPath, async (input, token) =>
        {
            var encrypted = await source.OpenReadAsync(verified.Manifest.Id, file.Name, token).ConfigureAwait(false);
            await using (encrypted.ConfigureAwait(false))
            {
                var plain = verified.Key.Decrypt(encrypted, file.Name);
                await using (plain.ConfigureAwait(false))
                {
                    await plain.CopyToAsync(input, 1024 * 1024, token).ConfigureAwait(false);
                }
            }
        }, cancellationToken).ConfigureAwait(false);
        if (exit != 0)
        {
            throw new RestoreException(RestoreReasons.RestoreFailed, $"pg_restore ended with exit code {exit}. Run the same restore again, or restore the safety backup.");
        }
    }

    private async Task RestoreFilesAsync(IBackupTarget source, VerifiedBackup verified, CancellationToken cancellationToken)
    {
        foreach (var root in roots)
        {
            ArchiveRestore.Empty(root);
            var file = verified.Manifest.Files.FirstOrDefault(f => f.Role == root.Role);
            if (file is null)
            {
                continue;
            }

            var encrypted = await source.OpenReadAsync(verified.Manifest.Id, file.Name, cancellationToken).ConfigureAwait(false);
            await using (encrypted.ConfigureAwait(false))
            {
                var plain = verified.Key.Decrypt(encrypted, file.Name);
                await using (plain.ConfigureAwait(false))
                {
                    await ArchiveRestore.ExtractAsync(root, plain, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    // Step 8: every complete backup on the configured target gets its succeeded row (the restored one too, which the dump
    // caught running; its row goes when it came from a --source folder and the target does not hold it), then instance.restored with its audit row in the same transaction.
    private async Task ReconcileAsync(BackupManifest restored, BackupId? safety, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var manifests = await BackupTargetReads.ManifestsAsync(target, cancellationToken).ConfigureAwait(false);
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        var committer = scope.ServiceProvider.GetRequiredService<ChangeCommitter>();
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var manifest in manifests)
        {
            await RunStore.RecordCompleteAsync(connection, transaction, manifest, target.Name, settings.RetentionDays, cancellationToken).ConfigureAwait(false);
        }

        if (manifests.All(m => m.Id != restored.Id))
        {
            await RunStore.DeleteAsync(connection, transaction, restored.Id, cancellationToken).ConfigureAwait(false);
        }

        var payload = new InstanceRestored(restored.Id, safety, restored.OrvanoVersion, OrvanoVersion.Current);
        await outbox.WriteAsync(connection, transaction, InstanceRestored.Definition, null, null, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(InstanceRestored.Type, "backup", restored.Id.ToString(),
            AuditDiff.Of(null, [("safety_backup_id", safety?.ToString()), ("backup_version", restored.OrvanoVersion), ("orvano_version", OrvanoVersion.Current)]),
            null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    private async Task InScopeAsync<T>(Func<T, Task> work)
        where T : notnull
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await work(scope.ServiceProvider.GetRequiredService<T>()).ConfigureAwait(false);
    }

    private static long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Sizes(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GiB" : $"{bytes / (double)(1L << 20):0.#} MiB";

    // Only Postgres's own message text and the exception type: never a connection string or a tool's output.
    private static string Describe(Exception exception) => exception switch
    {
        PostgresException postgres => $"{postgres.SqlState} {postgres.MessageText}.",
        _ => $"{exception.GetType().Name}.",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore of {BackupId} passed step {Step}")]
    private static partial void LogStep(ILogger logger, BackupId backupId, string step);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restore of {BackupId} failed with {Error}")]
    private static partial void LogFailed(ILogger logger, BackupId backupId, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored the instance from {BackupId}; safety backup {SafetyBackupId}")]
    private static partial void LogRestored(ILogger logger, BackupId backupId, BackupId? safetyBackupId);
}
