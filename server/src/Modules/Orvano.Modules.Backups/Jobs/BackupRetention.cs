using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Jobs;

/// <summary>
/// The deletes of the retention and of a deleted project (spec 0092, AC-7). Each backup goes target files first, then
/// its row with <c>backup.expired</c> and its audit row in one transaction; a row is never deleted while its files
/// may still be there.
/// </summary>
internal sealed class BackupExpiry(NpgsqlDataSource database, IBackupTarget target, IOutboxWriter outbox, IAuditWriter audit, ChangeCommitter committer, TimeProvider clock)
{
    public async Task ExpireAsync(BackupRun run, CancellationToken cancellationToken)
    {
        await target.DeleteAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await RunStore.DeleteAsync(connection, transaction, run.Id, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var payload = new BackupChanged(run.Id, run.Kind, run.Target, run.ProjectId);
        await outbox.WriteAsync(connection, transaction, BackupChanged.Expired, null, run.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(BackupChanged.ExpiredType, "backup", run.Id.ToString(),
            AuditDiff.Of([("kind", run.Kind), ("target", run.Target)], null), null, run.ProjectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <c>backups.trim</c>, hourly at half past (spec 0092, AC-7). It holds the run lock, so it never deletes under a running
/// backup or restore, and skips the hour when the lock is taken. It expires each succeeded backup past <c>expires_at</c>
/// except the newest succeeded instance backup and any a queued restore names, then deletes failed runs older than the
/// retention (their files first; a row stays while its files cannot be deleted), folders or prefixes with no manifest and no row older than a day, and S3 multipart leftovers older than a
/// day. Those three write no event (a named exception of spec 0092).
/// </summary>
internal sealed partial class TrimBackupsJob(
    NpgsqlDataSource database,
    IBackupTarget target,
    BackupExpiry expiry,
    IOptions<BackupsOptions> options,
    TimeProvider clock,
    ILogger<TrimBackupsJob> logger) : IJobHandler<NoPayload>
{
    public static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var held = await BackupLocks.TryTakeRunAsync(database, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            LogBusy(logger);
            return;
        }

        await using (held.ConfigureAwait(false))
        {
            await TrimHeldAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TrimHeldAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        List<BackupRun> expired;
        List<BackupId> failed;
        HashSet<BackupId> known;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            expired = await RunStore.ExpiredAsync(connection, now, cancellationToken).ConfigureAwait(false);
            failed = await RunStore.FailedBeforeAsync(connection, now - TimeSpan.FromDays(options.Value.RetentionDays), cancellationToken).ConfigureAwait(false);
        }

        foreach (var run in expired)
        {
            // A restore asked for since the list was read keeps its backup until it ended.
            if (!await IsRestoringAsync(run.Id, cancellationToken).ConfigureAwait(false))
            {
                await expiry.ExpireAsync(run, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var id in failed)
        {
            await DeleteFailedAsync(id, cancellationToken).ConfigureAwait(false);
        }

        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            known = await RunStore.AllIdsAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        // A folder or prefix with no manifest and no row is a crash's leftover; one with a row belongs to a running or
        // failed run, which the runner or the failed row's trim cleans.
        foreach (var (id, lastWrite, complete) in await target.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!complete && !known.Contains(id) && lastWrite < now - LeftoverAge)
            {
                await target.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }

        await target.CleanLeftoversAsync(now - LeftoverAge, cancellationToken).ConfigureAwait(false);
        LogTrimmed(logger, expired.Count);
    }

    private async Task<bool> IsRestoringAsync(BackupId id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await RestoreStore.AnyOpenForAsync(connection, id, cancellationToken).ConfigureAwait(false);
    }

    // A run may fail with files it could not delete, a manifest among them, which the leftover rule would never take.
    private async Task DeleteFailedAsync(BackupId id, CancellationToken cancellationToken)
    {
        try
        {
            await target.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException exception)
        {
            LogKept(logger, id, exception.Reason);
            return;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RunStore.DeleteAsync(connection, transaction, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The files of the failed backup {BackupId} could not be deleted ({Reason}); the next trim tries again")]
    private static partial void LogKept(ILogger logger, BackupId backupId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "A backup or restore holds the run lock; the trim waits for the next hour")]
    private static partial void LogBusy(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The backup retention expired {Count} backups")]
    private static partial void LogTrimmed(ILogger logger, int count);
}

/// <summary>On <c>project.deleted</c>, queues <c>backups.forget_project</c> (spec 0092, AC-7).</summary>
internal sealed class BackupsProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "backups_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, BackupJobs.ForgetProject, new BackupProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"backups.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>backups.forget_project</c> (spec 0092, AC-7): under the run lock, expires every <c>project</c> backup of a deleted
/// project. Its data inside instance backups stays until those expire.
/// </summary>
internal sealed class ForgetProjectBackupsJob(NpgsqlDataSource database, BackupExpiry expiry, TimeProvider clock) : IJobHandler<BackupProjectRef>
{
    public async Task HandleAsync(JobContext<BackupProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var held = await BackupLocks.WaitForRunAsync(database, clock, cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(BackupLocks.RunRetry);
        await using (held.ConfigureAwait(false))
        {
            List<BackupRun> runs;
            await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            {
                runs = await RunStore.ProjectBackupsAsync(connection, job.Payload.ProjectId, cancellationToken).ConfigureAwait(false);
            }

            foreach (var run in runs)
            {
                await expiry.ExpireAsync(run, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
