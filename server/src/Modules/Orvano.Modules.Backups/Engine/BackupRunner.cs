using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Engine;

/// <summary>A backup to run.</summary>
/// <param name="Id">Its ID.</param>
/// <param name="Kind"><c>nightly</c>, <c>manual</c>, <c>pre_restore</c> or <c>project</c>.</param>
/// <param name="ProjectId">The project of a project backup or a project's safety backup.</param>
/// <param name="Queued">Whether its row exists as <c>queued</c> (a request); otherwise the run inserts it as running.</param>
/// <param name="RequestedBy">Who asked, or null for the system.</param>
internal sealed record BackupRequest(BackupId Id, string Kind, ProjectId? ProjectId, bool Queued, RequestedBy? RequestedBy);

/// <summary>How a run ended: its row after the end, or null when it was no longer queued.</summary>
internal sealed record BackupOutcome(BackupRun? Run)
{
    public bool Succeeded => Run?.Status == RunStatuses.Succeeded;
}

/// <summary>The lock names that order this feature's work (spec 0092, AC-6).</summary>
internal static class BackupLocks
{
    /// <summary>Held by every backup and project restore for its whole run.</summary>
    public const string Run = "orvano.backups.run";

    /// <summary>The transaction lock a request takes before it checks that nothing is open.</summary>
    public const string Request = "orvano.backups.request";

    /// <summary>How long a job waits in place for the run lock before it gives its worker back and retries later.</summary>
    public static readonly TimeSpan RunWait = TimeSpan.FromMinutes(10);

    /// <summary>How long a job that gave up waiting sleeps before its next try (100 tries cover about a day).</summary>
    public static readonly TimeSpan RunRetry = TimeSpan.FromMinutes(15);

    /// <summary>How long a backup waits for the fence before it fails with <c>fence_busy</c>.</summary>
    public static readonly TimeSpan FenceWait = TimeSpan.FromMinutes(10);

    /// <summary>Tries the run lock on a connection of its own; null while another backup or restore holds it.</summary>
    public static async Task<IAsyncDisposable?> TryTakeRunAsync(NpgsqlDataSource database, CancellationToken cancellationToken) =>
        await BackupFence.TryTakeAsync(database, Run, shared: false, cancellationToken).ConfigureAwait(false);

    /// <summary>Waits up to <see cref="RunWait"/> for the run lock, trying every two seconds; null when it stayed taken.</summary>
    public static async Task<IAsyncDisposable?> WaitForRunAsync(NpgsqlDataSource database, TimeProvider clock, CancellationToken cancellationToken)
    {
        var until = clock.GetUtcNow() + RunWait;
        while (true)
        {
            if (await TryTakeRunAsync(database, cancellationToken).ConfigureAwait(false) is { } held)
            {
                return held;
            }

            if (clock.GetUtcNow() >= until)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), clock, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>A run step failed with a stable reason; the message is safe to log.</summary>
internal sealed class BackupFailedException(string reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The one backup engine (spec 0092, AC-2 to AC-6), for the nightly job, a request, the CLI's <c>backup create</c>, a
/// project restore's safety backup and feature 95's upgrade. The caller holds the run lock (<see cref="BackupLocks.Run"/>).
/// It marks the row running, takes the fence, records the projects' fingerprints and the migrations, dumps the database
/// with <c>pg_dump</c>, archives the three folders (instance kinds), releases the fence, writes the manifest last and marks
/// the row succeeded; any failure deletes what it wrote and marks the row failed with a stable reason, except that a
/// complete backup is deleted only after its row says it did not succeed. Every row change
/// writes its event and audit row in the same transaction.
/// </summary>
internal sealed partial class BackupRunner(
    NpgsqlDataSource database,
    IOptions<BackupsOptions> options,
    IBackupTarget target,
    BackupKeys keys,
    BackupFence fence,
    PgTools tools,
    BackupDatabase platform,
    IProjectDirectory projects,
    ISchemaFingerprint fingerprints,
    IStoreIdentity store,
    IEnumerable<IBackedUpRoot> roots,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    TimeProvider time,
    ILogger<BackupRunner> logger)
{
    // How often the dump starts again because a project's tables changed just before it read them.
    private const int DumpTries = 3;

    private static readonly string[] RoleOrder = ["storage", "functions", "sites"];

    /// <summary>Runs one backup to its end. Answers the row as it ended, or a null row when a queued request was no longer queued.</summary>
    public async Task<BackupOutcome> RunAsync(BackupRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.Value;
        var started = time.GetUtcNow();
        using var key = keys.Create(request.Id.Value);
        if (!await StartAsync(request, started, key.MasterKeyId, cancellationToken).ConfigureAwait(false))
        {
            return new BackupOutcome(null);
        }

        LogStarted(logger, request.Id, request.Kind);
        using var timeout = new CancellationTokenSource(settings.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        var clock = Stopwatch.StartNew();
        IBackupWriter? writer = null;
        var complete = false;
        try
        {
            writer = await target.BeginAsync(request.Id, token).ConfigureAwait(false);
            var manifest = await WriteContentAsync(request, started, writer, key, token).ConfigureAwait(false);
            await writer.WriteManifestAsync(manifest.Sign(key), token).ConfigureAwait(false);
            complete = true;
            return await SucceedAsync(request, manifest, clock.Elapsed, BackupKinds.RetentionDaysOf(request.Kind, settings.RetentionDays), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (Classify(exception, timeout, cancellationToken) is { } reason)
        {
            // Once the manifest is written only the last transaction is left, and a commit with no answer may have gone
            // through. So the row decides first: marking it failed changes a running row only and waits for an open commit.
            BackupOutcome? ended = null;
            if (complete && (ended = await FailAsync(request, reason, CancellationToken.None).ConfigureAwait(false)).Succeeded)
            {
                LogCommittedUnseen(logger, request.Id, request.Kind);
                return ended;
            }

            LogFailed(logger, request.Id, request.Kind, reason, exception is PostgresException postgres ? $"{nameof(PostgresException)} {postgres.SqlState}" : exception.GetType().Name);
            if (writer is not null)
            {
                try
                {
                    await writer.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (BackupTargetException abort)
                {
                    LogAbortFailed(logger, request.Id, abort.Reason);
                }
            }

            return ended ?? await FailAsync(request, reason, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (writer is not null)
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Ends a run that a crash left queued or running as <c>interrupted</c>, deleting what it wrote. Holds no lock itself.</summary>
    public async Task<BackupOutcome> FailInterruptedAsync(BackupRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        try
        {
            await target.DeleteAsync(run.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException exception)
        {
            LogAbortFailed(logger, run.Id, exception.Reason);
        }

        return await FailAsync(new BackupRequest(run.Id, run.Kind, run.ProjectId, true, run.RequestedBy), FailureReasons.Interrupted, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StartAsync(BackupRequest request, DateTimeOffset now, string masterKeyId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (request.Queued)
        {
            if (!await RunStore.StartAsync(connection, transaction, request.Id, now, masterKeyId, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        else
        {
            await RunStore.InsertAsync(connection, transaction, new BackupRun(request.Id, request.Kind, request.ProjectId, RunStatuses.Running, target.Name,
                request.RequestedBy, now, now, null, null, null, null, null, OrvanoVersion.Current, masterKeyId, null), cancellationToken).ConfigureAwait(false);
        }

        var payload = new BackupChanged(request.Id, request.Kind, target.Name, request.ProjectId);
        await outbox.WriteAsync(connection, transaction, BackupChanged.Started, null, request.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(BackupChanged.StartedType, "backup", request.Id.ToString(),
            AuditDiff.Of(null, [("kind", request.Kind), ("target", target.Name)]), null, request.ProjectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<BackupManifest> WriteContentAsync(BackupRequest request, DateTimeOffset createdAt, IBackupWriter writer, BackupKey key, CancellationToken cancellationToken)
    {
        var files = new List<ManifestFile>();
        long skipped = 0;
        (ManifestFile File, List<ManifestProject> Held)? dump = null;
        IReadOnlyList<KeyValuePair<string, string>> migrations;
        StoreFacts facts;

        var handle = await TakeFenceAsync(cancellationToken).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            await CheckServerAsync(cancellationToken).ConfigureAwait(false);
            migrations = await platform.NewestMigrationsAsync(cancellationToken).ConfigureAwait(false);
            facts = await store.ReadAsync(cancellationToken).ConfigureAwait(false);

            var databaseSize = await DatabaseSizeAsync(cancellationToken).ConfigureAwait(false);
            for (var attempt = 1; dump is null; attempt++)
            {
                dump = await DumpAsync(request, writer, key, databaseSize, last: attempt == DumpTries, cancellationToken).ConfigureAwait(false);
            }

            files.Add(dump.Value.File);
            if (BackupKinds.IsInstance(request.Kind, request.ProjectId))
            {
                foreach (var root in roots.OrderBy(r => Array.IndexOf(RoleOrder, r.Role)))
                {
                    if (FolderArchive.Measure(root, cancellationToken) is not { } expected)
                    {
                        continue;
                    }

                    files.Add(await WriteFileAsync(writer, key, BackupManifest.ArchiveFile(root.Role), root.Role, expected, async (output, token) =>
                        skipped += await FolderArchive.WriteAsync(root, output, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false));
                }
            }

            // A fence lost on the way (its idle connection was cut) let file deletes start, so the archives may lack files the
            // dump names.
            if (!await handle.IsHeldAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new BackupFailedException(FailureReasons.FenceBusy, "The connection that held the backup fence was lost while the backup ran.");
            }
        }

        return new BackupManifest(BackupManifest.CurrentFormat, request.Id, request.Kind, request.ProjectId, createdAt, time.GetUtcNow(), OrvanoVersion.Current,
            [.. migrations.Select(m => new ManifestMigration(m.Key, m.Value))], key.MasterKeyId, key.WrappedKey, facts.Backend, facts.StoreId,
            dump.Value.Held, files, skipped);
    }

    private async Task<HeldLock> TakeFenceAsync(CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + BackupLocks.FenceWait;
        while (true)
        {
            if (await fence.TryEnterExclusiveAsync(cancellationToken).ConfigureAwait(false) is { } handle)
            {
                return handle;
            }

            if (time.GetUtcNow() >= deadline)
            {
                throw new BackupFailedException(FailureReasons.FenceBusy, "A file delete held the backup fence for 10 minutes.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CheckServerAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT current_setting('server_version_num')::int");
        var number = (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (number / 10000 != PgTools.SupportedMajor)
        {
            throw new BackupFailedException(FailureReasons.DumpFailed, $"The database server's major version {number / 10000} is not {PgTools.SupportedMajor}, which the bundled pg_dump reads.");
        }
    }

    // About how large a dump may get: it is compressed and holds no index, so the whole database's size is more than enough.
    private async Task<long> DatabaseSizeAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT pg_database_size(current_database())");
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // The dump with the fingerprints that fit it, or null when a project's tables changed between the two. pg_dump writes
    // its first byte once it has its snapshot, its locks and the whole catalog, so the fingerprints are read again there,
    // before anything is stored. The last try keeps what it has: one project that may not restore alone is better than no backup.
    private async Task<(ManifestFile File, List<ManifestProject> Held)?> DumpAsync(BackupRequest request, IBackupWriter writer, BackupKey key, long expected, bool last,
        CancellationToken cancellationToken)
    {
        var held = await FingerprintsAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        List<string> arguments = ["--format=custom", "--compress=zstd:3", "--no-password"];
        if (request.ProjectId is { } projectId)
        {
            var schemas = held.Single().Schemas;
            if (schemas.Count == 0)
            {
                // With no --schema, pg_dump would dump every project.
                throw new BackupFailedException(FailureReasons.DumpFailed, $"The project {projectId} has no database any more, so there is nothing to back up.");
            }

            arguments.AddRange(schemas.Select(schema => $"--schema={schema}"));
        }
        else
        {
            arguments.Add("--exclude-table-data-and-children=logs.entries");

            // Rights on Postgres's own functions (spec 0101, AC-2) belong to a server, not to its data: startup sets
            // them, and a dump that carried them would name logins the target may not have.
            arguments.Add("--exclude-schema=pg_catalog");
        }

        ManifestFile? file = null;
        try
        {
            var exit = await tools.RunAsync(options.Value.PgToolsPath, "pg_dump", arguments, null, async (stdout, token) =>
            {
                var first = new byte[1];
                var read = await stdout.ReadAsync(first, token).ConfigureAwait(false);
                if (read > 0 && !last && !Same(held, await FingerprintsAsync(request.ProjectId, token).ConfigureAwait(false)))
                {
                    throw new TablesChangedException();
                }

                file = await WriteFileAsync(writer, key, BackupManifest.DatabaseFile, "database", expected, async (output, t) =>
                {
                    await output.WriteAsync(first.AsMemory(0, read), t).ConfigureAwait(false);
                    await stdout.CopyToAsync(output, 1024 * 1024, t).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                LogToolExit(logger, request.Id, "pg_dump", exit);
                throw new BackupFailedException(FailureReasons.DumpFailed, $"pg_dump ended with exit code {exit}.");
            }
        }
        catch (TablesChangedException)
        {
            return null;
        }

        return (file!, held);
    }

    private static bool Same(List<ManifestProject> before, List<ManifestProject> after) =>
        before.Count == after.Count && before.Zip(after).All(pair => pair.First.Id == pair.Second.Id
            && string.Equals(pair.First.Fingerprint, pair.Second.Fingerprint, StringComparison.Ordinal)
            && pair.First.Schemas.SequenceEqual(pair.Second.Schemas, StringComparer.Ordinal));

    // A project's tenant schemas, prj_<s> and every prj_<s>_<d>, from the catalog lookup a project delete uses (spec 0094, AC-21).
    private async Task<IReadOnlyList<string>> TenantSchemasAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await Orvano.Infrastructure.Database.TenantSchemas.FindSchemasAsync(connection, null, projectId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<ManifestProject>> FingerprintsAsync(ProjectId? only, CancellationToken cancellationToken)
    {
        var ids = only is { } projectId ? [projectId] : (await projects.ListAsync(cancellationToken).ConfigureAwait(false)).Select(p => p.Id).ToList();
        var held = new List<ManifestProject>();
        foreach (var id in ids)
        {
            held.Add(await FingerprintAsync(id, cancellationToken).ConfigureAwait(false));
        }

        return held;
    }

    // The fingerprint and the schema list come from two reads (the fingerprint is the Database module's), so a database
    // made or deleted between them would leave them disagreeing (the review): the list is read on both sides of the
    // fingerprint and the pair is kept only when both reads agree, a few tries before the run fails.
    private async Task<ManifestProject> FingerprintAsync(ProjectId id, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = await TenantSchemasAsync(id, cancellationToken).ConfigureAwait(false);
            var fingerprint = await fingerprints.ComputeAsync(id, cancellationToken).ConfigureAwait(false);
            var after = await TenantSchemasAsync(id, cancellationToken).ConfigureAwait(false);
            if (before.SequenceEqual(after, StringComparer.Ordinal))
            {
                return new ManifestProject(id, fingerprint, after);
            }
        }

        throw new BackupFailedException(FailureReasons.DumpFailed,
            $"The project {id}'s databases kept changing while the backup read them, so it was not backed up. Try again when no database is being created or deleted.");
    }

    private static async Task<ManifestFile> WriteFileAsync(IBackupWriter writer, BackupKey key, string name, string role, long expected,
        Func<Stream, CancellationToken, Task> produce, CancellationToken cancellationToken)
    {
        var file = await writer.CreateFileAsync(name, expected, cancellationToken).ConfigureAwait(false);
        await using (file.ConfigureAwait(false))
        {
            using var hashing = new HashingStream(file.Stream);
            var encrypt = key.Encrypt(hashing, name);
            await using (encrypt.ConfigureAwait(false))
            {
                await produce(encrypt, cancellationToken).ConfigureAwait(false);
                await encrypt.FinishAsync(cancellationToken).ConfigureAwait(false);
            }

            await file.CompleteAsync(cancellationToken).ConfigureAwait(false);
            return new ManifestFile(name, role, hashing.BytesWritten, hashing.Finish());
        }
    }

    private async Task<BackupOutcome> SucceedAsync(BackupRequest request, BackupManifest manifest, TimeSpan duration, int retentionDays, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var databaseBytes = manifest.Files.Where(f => f.Role == "database").Sum(f => f.Bytes);
        var filesBytes = manifest.Files.Where(f => f.Role != "database").Sum(f => f.Bytes);
        var result = new RunSucceeded(now, now.AddDays(retentionDays), databaseBytes, filesBytes, databaseBytes + filesBytes);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await RunStore.SucceedAsync(connection, transaction, request.Id, result, cancellationToken).ConfigureAwait(false);
        await RunStore.AddProjectsAsync(connection, transaction, request.Id, manifest.Projects, cancellationToken).ConfigureAwait(false);
        var payload = new BackupSucceeded(request.Id, request.Kind, target.Name, result.TotalBytes, databaseBytes, filesBytes, (long)duration.TotalMilliseconds, request.ProjectId);
        await outbox.WriteAsync(connection, transaction, BackupSucceeded.Definition, null, request.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(BackupSucceeded.Type, "backup", request.Id.ToString(),
            AuditDiff.Of([("status", RunStatuses.Running)], [("status", RunStatuses.Succeeded), ("total_bytes", result.TotalBytes), ("expires_at", result.ExpiresAt)]),
            null, request.ProjectId, now), cancellationToken).ConfigureAwait(false);
        var run = await RunStore.FindAsync(connection, transaction, request.Id, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        LogSucceeded(logger, request.Id, request.Kind, result.TotalBytes, (long)duration.TotalMilliseconds);
        return new BackupOutcome(run);
    }

    private async Task<BackupOutcome> FailAsync(BackupRequest request, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await RunStore.FailAsync(connection, transaction, request.Id, now, reason, cancellationToken).ConfigureAwait(false))
        {
            var payload = new BackupFailed(request.Id, request.Kind, target.Name, reason, request.ProjectId);
            await outbox.WriteAsync(connection, transaction, BackupFailed.Definition, null, request.ProjectId, null, payload, now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(BackupFailed.Type, "backup", request.Id.ToString(),
                AuditDiff.Of(null, [("status", RunStatuses.Failed), ("failure_reason", reason)]), null, request.ProjectId, now), cancellationToken).ConfigureAwait(false);
        }

        var run = await RunStore.FindAsync(connection, transaction, request.Id, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return new BackupOutcome(run);
    }

    /// <summary>The stable reason of a failure, or null for one that must not be caught (none today).</summary>
    internal static string? Classify(Exception exception, CancellationTokenSource timeout, CancellationToken caller) => exception switch
    {
        BackupFailedException failed => failed.Reason,
        BackupTargetException target => target.Reason,
        OperationCanceledException when caller.IsCancellationRequested => FailureReasons.Interrupted,
        OperationCanceledException when timeout.IsCancellationRequested => FailureReasons.Timeout,
        PgToolsMissingException => FailureReasons.DumpFailed,
        IOException io when LocalTarget.IsOutOfSpace(io) => FailureReasons.OutOfSpace,
        _ => FailureReasons.Internal,
    };

    private sealed class TablesChangedException : Exception;

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {BackupId} ({Kind}) started")]
    private static partial void LogStarted(ILogger logger, BackupId backupId, string kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {BackupId} ({Kind}) succeeded: {Bytes} bytes in {DurationMs} ms")]
    private static partial void LogSucceeded(ILogger logger, BackupId backupId, string kind, long bytes, long durationMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup {BackupId} ({Kind}) succeeded: the database did not answer its last commit, but the row says it went through")]
    private static partial void LogCommittedUnseen(ILogger logger, BackupId backupId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup {BackupId} ({Kind}) failed: {Reason} ({ErrorType})")]
    private static partial void LogFailed(ILogger logger, BackupId backupId, string kind, string reason, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup {BackupId}: {Tool} ended with exit code {ExitCode}")]
    private static partial void LogToolExit(ILogger logger, BackupId backupId, string tool, int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Backup {BackupId}: deleting its partial files failed ({Reason}); the trim removes them later")]
    private static partial void LogAbortFailed(ILogger logger, BackupId backupId, string reason);
}
