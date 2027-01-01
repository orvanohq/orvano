using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Restore;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Jobs;

/// <summary>
/// <c>backups.restore_project</c> (spec 0092, AC-13): under the run lock, moves the restore to <c>running</c>, takes a
/// <c>pre_restore</c> backup of the project's current rows, verifies the chosen backup and streams its decrypted dump
/// into the Database module's <see cref="IProjectRowsRestore"/>, which replaces every table's rows in one transaction
/// or changes nothing. The restore's success, its event and its audit row commit in that same transaction. The plaintext dump never touches the disk.
/// </summary>
internal sealed partial class RestoreProjectJob(
    NpgsqlDataSource database,
    BackupRunner runner,
    BackupVerifier verifier,
    IBackupTarget target,
    IProjectRowsRestore rows,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IOptions<BackupsOptions> options,
    TimeProvider clock,
    ILogger<RestoreProjectJob> logger) : IJobHandler<RestoreProject>
{
    public async Task HandleAsync(JobContext<RestoreProject> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var held = await BackupLocks.WaitForRunAsync(database, clock, cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(BackupLocks.RunRetry);
        await using (held.ConfigureAwait(false))
        {
            await RunHeldAsync(job.Payload.RestoreId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunHeldAsync(RestoreId id, CancellationToken cancellationToken)
    {
        ProjectRestore? restore;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            restore = await RestoreStore.FindAsync(connection, null, id, cancellationToken).ConfigureAwait(false);
        }

        if (restore is null || restore.Status is RunStatuses.Succeeded or RunStatuses.Failed)
        {
            return;
        }

        if (restore.Status == RunStatuses.Running)
        {
            // Only a crash leaves a restore running while its job runs again: the load rolled back with the process.
            await FailAsync(restore, "interrupted", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (restore.BackupId is null)
        {
            // Its backup expired between the request and this job.
            await FailAsync(restore, "download_failed", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!await StartAsync(restore, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.Timeout);
        try
        {
            var loaded = await RestoreAsync(restore, timeout.Token).ConfigureAwait(false);
            LogRestored(logger, restore.Id, loaded.Tables, loaded.Rows);
        }
        catch (RestoreFailure failure)
        {
            await FailAsync(restore, failure.Reason, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await FailAsync(restore, "timeout", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await FailAsync(restore, "internal", cancellationToken, exception.GetType().Name).ConfigureAwait(false);
        }
    }

    private async Task<ProjectRowsRestored> RestoreAsync(ProjectRestore restore, CancellationToken cancellationToken)
    {
        if (restore.BackupId is not { } backupId)
        {
            throw new RestoreFailure("download_failed");
        }

        string fingerprint;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            fingerprint = (await RunStore.FindForProjectAsync(connection, null, restore.ProjectId, backupId, cancellationToken).ConfigureAwait(false))?.Fingerprint
                ?? throw new RestoreFailure("download_failed");
        }

        // A backup of what the restore replaces, under the run lock this job already holds.
        var safety = BackupId.New();
        var outcome = await runner.RunAsync(new BackupRequest(safety, BackupKinds.PreRestore, restore.ProjectId, Queued: false,
            new RequestedBy("account", restore.RequestedBy.ToString())), cancellationToken).ConfigureAwait(false);
        if (!outcome.Succeeded)
        {
            throw new RestoreFailure("safety_backup_failed");
        }

        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await RestoreStore.SetSafetyAsync(connection, restore.Id, safety, cancellationToken).ConfigureAwait(false);
        }

        VerifiedBackup verified;
        try
        {
            verified = await verifier.VerifyAsync(target, backupId, cancellationToken).ConfigureAwait(false);
        }
        catch (RestoreException exception)
        {
            throw new RestoreFailure(exception.Reason == RestoreReasons.KeyMissing ? "key_missing" : "download_failed");
        }
        catch (BackupTargetException)
        {
            throw new RestoreFailure("download_failed");
        }

        using (verified)
        {
            var file = verified.Manifest.Database ?? throw new RestoreFailure("download_failed");
            try
            {
                return await rows.RestoreAsync(restore.ProjectId, fingerprint, options.Value.PgToolsPath, async (input, token) =>
                {
                    var encrypted = await target.OpenReadAsync(backupId, file.Name, token).ConfigureAwait(false);
                    await using (encrypted.ConfigureAwait(false))
                    {
                        var plain = verified.Key.Decrypt(encrypted, file.Name);
                        await using (plain.ConfigureAwait(false))
                        {
                            await plain.CopyToAsync(input, 1024 * 1024, token).ConfigureAwait(false);
                        }
                    }
                }, (connection, transaction, loaded) => SucceedAsync((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, restore, safety, loaded, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectRowsRestoreException exception)
            {
                throw new RestoreFailure(exception.Reason);
            }
            catch (Exception exception) when (exception is BackupTargetException or CryptographicException)
            {
                throw new RestoreFailure("download_failed");
            }
        }
    }

    private async Task<bool> StartAsync(ProjectRestore restore, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, restore.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            await RestoreStore.FailAsync(connection, transaction, restore.Id, now, "internal", cancellationToken).ConfigureAwait(false);
            await WriteFailedAsync(connection, transaction, restore, "internal", now, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (!await RestoreStore.StartAsync(connection, transaction, restore.Id, now, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var payload = new DbRestoreChanged(restore.Id, restore.BackupId!.Value);
        await outbox.WriteAsync(connection, transaction, DbRestoreChanged.Started, null, restore.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(DbRestoreChanged.StartedType, "db_restore", restore.Id.ToString(),
            AuditDiff.Of([("status", RunStatuses.Queued)], [("status", RunStatuses.Running)]), null, restore.ProjectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // On the load's own transaction. The changed rows write no row events: they ride on db_restore.succeeded (a named
    // exception of spec 0092).
    private async Task SucceedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectRestore restore, BackupId safety, ProjectRowsRestored loaded,
        CancellationToken cancellationToken)
    {
        var (tables, count) = loaded;
        var now = clock.GetUtcNow();
        if (!await RestoreStore.SucceedAsync(connection, transaction, restore.Id, now, tables, count, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"The restore {restore.Id} is no longer running, so its rows roll back.");
        }

        var payload = new DbRestoreSucceeded(restore.Id, restore.BackupId!.Value, safety, tables, count);
        await outbox.WriteAsync(connection, transaction, DbRestoreSucceeded.Definition, null, restore.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(DbRestoreSucceeded.Type, "db_restore", restore.Id.ToString(),
            AuditDiff.Of([("status", RunStatuses.Running)], [("status", RunStatuses.Succeeded), ("tables", tables), ("rows", count), ("safety_backup_id", safety.ToString())]),
            null, restore.ProjectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }

    // A success whose commit got no answer may have gone through. Its row decides: this changes an open restore only, and
    // waits for an open commit.
    private async Task FailAsync(ProjectRestore restore, string reason, CancellationToken cancellationToken, string? error = null)
    {
        var now = clock.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await RestoreStore.FailAsync(connection, transaction, restore.Id, now, reason, cancellationToken).ConfigureAwait(false))
        {
            LogCommittedUnseen(logger, restore.Id);
            return;
        }

        await WriteFailedAsync(connection, transaction, restore, reason, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        LogFailed(logger, restore.Id, error ?? reason);
    }

    private async Task WriteFailedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectRestore restore, string reason, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var payload = new DbRestoreFailed(restore.Id, restore.BackupId, reason);
        await outbox.WriteAsync(connection, transaction, DbRestoreFailed.Definition, null, restore.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(DbRestoreFailed.Type, "db_restore", restore.Id.ToString(),
            AuditDiff.Of(null, [("status", RunStatuses.Failed), ("failure_reason", reason)]), null, restore.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore {RestoreId} failed with {Reason}")]
    private static partial void LogFailed(ILogger logger, RestoreId restoreId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} had already ended: the database did not answer its last commit, but the row says it went through")]
    private static partial void LogCommittedUnseen(ILogger logger, RestoreId restoreId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} loaded {Tables} tables and {Rows} rows")]
    private static partial void LogRestored(ILogger logger, RestoreId restoreId, int tables, long rows);

    private sealed class RestoreFailure(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }
}
