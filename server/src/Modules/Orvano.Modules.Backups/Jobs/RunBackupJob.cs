using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Jobs;

/// <summary>
/// <c>backups.run</c> (spec 0092, AC-1 and AC-6): holds the run lock for the whole run (it waits up to ten minutes while
/// another backup or restore holds it, then tries again in fifteen), ends any run a crash left running as <c>interrupted</c>, then runs the nightly
/// backup (with no ID; nothing while <c>Backups:Enabled</c> is false) or the queued request its payload names.
/// </summary>
internal sealed partial class RunBackupJob(
    NpgsqlDataSource database,
    BackupRunner runner,
    IOptions<BackupsOptions> options,
    TimeProvider clock,
    ILogger<RunBackupJob> logger) : IJobHandler<RunBackup>
{
    public async Task HandleAsync(JobContext<RunBackup> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Payload.BackupId is null && !options.Value.Enabled)
        {
            return;
        }

        var held = await BackupLocks.WaitForRunAsync(database, clock, cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(BackupLocks.RunRetry);
        await using (held.ConfigureAwait(false))
        {
            await RunHeldAsync(job.Payload.BackupId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunHeldAsync(BackupId? id, CancellationToken cancellationToken)
    {
        await BackupCleanup.FailInterruptedAsync(database, runner, except: id, cancellationToken).ConfigureAwait(false);
        if (id is not { } backupId)
        {
            await runner.RunAsync(new BackupRequest(BackupId.New(), BackupKinds.Nightly, null, Queued: false, RequestedBy: null), cancellationToken).ConfigureAwait(false);
            return;
        }

        BackupRun? run;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            run = await RunStore.FindAsync(connection, null, backupId, cancellationToken).ConfigureAwait(false);
        }

        if (run is null || run.Status == RunStatuses.Succeeded || run.Status == RunStatuses.Failed)
        {
            LogNothingToDo(logger, backupId);
            return;
        }

        if (run.Status == RunStatuses.Running)
        {
            // This job ran before and crashed mid run: its files are partial.
            await runner.FailInterruptedAsync(run, cancellationToken).ConfigureAwait(false);
            return;
        }

        await runner.RunAsync(new BackupRequest(run.Id, run.Kind, run.ProjectId, Queued: true, run.RequestedBy), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {BackupId} is no longer queued; nothing to do")]
    private static partial void LogNothingToDo(ILogger logger, BackupId backupId);
}

/// <summary>Ends runs a crash left behind. Only a holder of the run lock calls it, so no live run is touched.</summary>
internal static class BackupCleanup
{
    public static async Task FailInterruptedAsync(NpgsqlDataSource database, BackupRunner runner, BackupId? except, CancellationToken cancellationToken)
    {
        List<BackupRun> stale = [];
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            var ids = await RunStore.RunningIdsAsync(connection, cancellationToken).ConfigureAwait(false);
            foreach (var id in ids)
            {
                if (except is { } skip && skip == id)
                {
                    continue;
                }

                if (await RunStore.FindAsync(connection, null, id, cancellationToken).ConfigureAwait(false) is { } run)
                {
                    stale.Add(run);
                }
            }
        }

        foreach (var run in stale)
        {
            await runner.FailInterruptedAsync(run, cancellationToken).ConfigureAwait(false);
        }
    }
}
