using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Cleanup;

/// <summary>The <c>sites_projects</c> consumer (spec 0076, AC-12): a deleted project's sites are forgotten by a job.</summary>
internal sealed class SitesProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "sites_projects";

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
            await queue.EnqueueAsync(context.Connection, context.Transaction, SitesJobs.ForgetProject, new SitesProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"sites.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>sites.forget_project</c>: deletes a deleted project's rows in <c>sites</c> and its folder, holding the backup fence
/// shared (spec 0092, AC-5); while a backup holds it, the job tries again in 5 minutes instead.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, SiteFiles files, IBackupFence backupFence, ILogger<ForgetProjectJob> logger)
    : IJobHandler<SitesProjectRef>
{
    public async Task HandleAsync(JobContext<SitesProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var fence = await backupFence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(IBackupFence.RetryDelay);
        int sites;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

            // Spec 0083, AC-12: the domains go first, since their foreign keys to sites are NO ACTION.
            await using (var domains = SitesSql.Command("DELETE FROM sites.domains WHERE project_id = $1", connection, transaction, SitesSql.Uuid(projectId.Value)))
            {
                await domains.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Deployments, their files and the blobs go with their sites.
            await using (var delete = SitesSql.Command("DELETE FROM sites.sites WHERE project_id = $1", connection, transaction, SitesSql.Uuid(projectId.Value)))
            {
                sites = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        files.DeleteProject(projectId);
        LogForgot(logger, projectId, sites);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot the sites of project {ProjectId}: {Sites} sites")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int sites);
}

/// <summary>
/// <c>sites.delete_files</c>: after a site delete, waits up to 30 seconds for the site's file lock (an upload may still
/// run), then deletes the site's folder. A lock it cannot get tries again later; after the last try it logs the site ID.
/// It deletes only while holding the backup fence shared (spec 0092, AC-5); while a backup holds it, it tries again in 5 minutes.
/// </summary>
internal sealed partial class DeleteFilesJob(SiteFiles files, SiteFileLock fileLock, IBackupFence backupFence, TimeProvider time, ILogger<DeleteFilesJob> logger)
    : IJobHandler<DeleteSiteFiles>
{
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);

    public async Task HandleAsync(JobContext<DeleteSiteFiles> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        await using var held = await fileLock.TakeAsync(payload.SiteId, LockWait, time, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            if (job.Attempt >= SitesJobs.DeleteFiles.Options.MaxAttempts)
            {
                LogGaveUp(logger, payload.SiteId);
                return;
            }

            throw new JobRetryException(TimeSpan.FromMinutes(1));
        }

        await using var fence = await backupFence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(IBackupFence.RetryDelay);
        files.DeleteSite(payload.ProjectId, payload.SiteId);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gave up deleting the files of site {SiteId}: its file lock stayed held; the daily sweep removes them")]
    private static partial void LogGaveUp(ILogger logger, SiteId siteId);
}

/// <summary>
/// The daily <c>sites.sweep</c> (spec 0076, AC-12): under each site's file lock taken without waiting (a busy site waits
/// for the next day), deletes blob files no <c>sites.blobs</c> row names that are older than a day; deletes folders of
/// sites and projects that no longer exist, older than a day; and <c>tmp/</c> files older than a day. A source tar is kept
/// while its deployment is queued, building or ready (spec 0092, AC-18: a ready Next.js deployment's image can be built
/// again after a restore). The file walk runs only while holding the backup fence shared (spec 0092, AC-5); while a
/// backup holds it, the sweep tries again in 5 minutes.
/// </summary>
internal sealed partial class SweepJob(NpgsqlDataSource database, SiteFiles files, SiteFileLock fileLock, IProjectDirectory projects, IOutboxWriter outbox,
    IAuditWriter audit, IJobQueue queue, ITenantLog tenantLog, IOptions<SitesOptions> options, TimeProvider time, Domains.DomainRoutes domainRoutes,
    IFunctionDirectory functionDirectory, IBackupFence backupFence, ILogger<SweepJob> logger) : IJobHandler<NoPayload>
{
    public static readonly TimeSpan MinAge = TimeSpan.FromDays(1);

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        await using (var fence = await backupFence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new JobRetryException(IBackupFence.RetryDelay))
        {
            await SweepFilesAsync(cancellationToken).ConfigureAwait(false);
        }

        await DetachDanglingAsync(cancellationToken).ConfigureAwait(false);
        await QueueStaleRebuildsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Spec 0092, AC-18: an image rebuild whose mark outlived its job is queued again.</summary>
    private async Task QueueStaleRebuildsAsync(CancellationToken cancellationToken)
    {
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
            {
                await SitesSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                await Builds.RestoreSiteImagesJob.QueueStaleAsync(connection, transaction, queue, project, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SweepFilesAsync(CancellationToken cancellationToken)
    {
        var before = time.GetUtcNow() - MinAge;
        var (blobs, folders, temps, sources, stale) = (0, 0, 0, 0, 0);
        foreach (var temp in SafeFiles(files.Temp))
        {
            if (File.GetLastWriteTimeUtc(temp) < before.UtcDateTime)
            {
                SiteFiles.TryDelete(temp);
                temps++;
            }
        }

        foreach (var projectFolder in SafeFolders(files.ProjectsRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(projectFolder), "N", out var projectGuid))
            {
                continue;
            }

            var projectId = ProjectId.From(projectGuid);
            if (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            {
                if (Directory.GetLastWriteTimeUtc(projectFolder) < before.UtcDateTime)
                {
                    SiteFiles.DeleteFolder(projectFolder);
                    folders++;
                }

                continue;
            }

            stale += await FailStaleAsync(projectId, cancellationToken).ConfigureAwait(false);
            var sites = await SiteIdsAsync(projectId, cancellationToken).ConfigureAwait(false);
            var active = await ActiveAsync(projectId, cancellationToken).ConfigureAwait(false);
            foreach (var siteFolder in SafeFolders(files.SitesFolder(projectId)))
            {
                if (!Guid.TryParseExact(Path.GetFileName(siteFolder), "N", out var siteGuid))
                {
                    continue;
                }

                var siteId = SiteId.From(siteGuid);
                await using var held = await fileLock.TryTakeAsync(siteId, cancellationToken).ConfigureAwait(false);
                if (held is null)
                {
                    continue;
                }

                if (!sites.Contains(siteGuid))
                {
                    if (Directory.GetLastWriteTimeUtc(siteFolder) < before.UtcDateTime)
                    {
                        SiteFiles.DeleteFolder(siteFolder);
                        folders++;
                    }

                    continue;
                }

                // Spec 0082: a source tar outlives its build only when a delete raced it, or (spec 0092) its deployment is ready.
                foreach (var source in SafeFiles(files.SourcesFolder(projectId, siteId)))
                {
                    var id = Path.GetFileNameWithoutExtension(source);
                    if ((!Guid.TryParseExact(id, "N", out var deployment) || !active.Contains(deployment)) && File.GetLastWriteTimeUtc(source) < before.UtcDateTime)
                    {
                        SiteFiles.TryDelete(source);
                        sources++;
                    }
                }

                var named = await BlobsAsync(projectId, siteId, cancellationToken).ConfigureAwait(false);
                foreach (var blob in SafeFilesDeep(files.BlobsFolder(projectId, siteId)))
                {
                    var name = Path.GetFileName(blob);
                    if (!named.Contains(name) && File.GetLastWriteTimeUtc(blob) < before.UtcDateTime)
                    {
                        SiteFiles.TryDelete(blob);
                        blobs++;
                    }
                }
            }
        }

        LogSwept(logger, blobs, folders, temps, sources, stale);
    }

    /// <summary>
    /// Spec 0083, AC-12: a domain whose function is gone (a delete that raced an attach) is detached by the same
    /// <c>sites.detach_function</c> job the <c>function.deleted</c> consumer queues.
    /// </summary>
    private async Task DetachDanglingAsync(CancellationToken cancellationToken)
    {
        var targets = await domainRoutes.FunctionTargetsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (projectId, functions) in targets)
        {
            var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
            if (project is null)
            {
                continue;
            }

            var names = await functionDirectory.NamesAsync(projectId, functions, cancellationToken).ConfigureAwait(false);
            var gone = functions.Where(f => !names.ContainsKey(f)).ToList();
            if (gone.Count == 0)
            {
                continue;
            }

            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var functionId in gone)
            {
                await queue.EnqueueAsync(connection, transaction, Domains.DomainJobs.DetachFunction, new Domains.DetachFunction(projectId, functionId),
                    new EnqueueOptions { DedupeKey = $"sites.detach_function:{functionId}", OrganizationId = project.OrganizationId, ProjectId = projectId },
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fails with <c>interrupted</c> every build of the project still active past <c>Sites:Builds:Timeout</c> plus
    /// <c>QueueTimeout</c> plus an hour (its job is gone), under the site and deployment row locks, with its event and
    /// audit row, its <c>system</c> log line and its image removal.
    /// </summary>
    private async Task<int> FailStaleAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return 0;
        }

        var builds = options.Value.Builds;
        var now = time.GetUtcNow();
        var cutoff = now - builds.Timeout - builds.QueueTimeout - TimeSpan.FromHours(1);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var candidates = new List<(Guid Deployment, Guid Site, string Name)>();
        await using (var find = SitesSql.Command("""
            SELECT d.id, s.id, s.name FROM sites.deployments d JOIN sites.sites s ON s.id = d.site_id
             WHERE d.project_id = $1 AND d.status IN ('queued', 'building') AND d.created_at < $2
             ORDER BY s.id, d.id
            """, connection, transaction, SitesSql.Uuid(projectId.Value), SitesSql.Time(cutoff)))
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }

        var failed = new List<SiteDeploymentId>();
        var entries = new List<TenantLogEntry>();
        foreach (var (deploymentGuid, siteGuid, name) in candidates)
        {
            await using (var lockSite = SitesSql.Command("SELECT 1 FROM sites.sites WHERE id = $1 FOR UPDATE", connection, transaction, SitesSql.Uuid(siteGuid)))
            {
                await lockSite.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var deployment = await Deployments.DeploymentStore.FindInProjectAsync(connection, transaction, projectId, SiteDeploymentId.From(deploymentGuid),
                cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (deployment is not { IsActive: true })
            {
                continue;
            }

            deployment = await Builds.SiteBuildLogs.AppendAsync(connection, transaction, deployment,
                [new Builds.PendingSiteLine(Wire.Functions.FunctionBuildLogSource.System, "build interrupted")], builds.MaxLogBytes, now, cancellationToken)
                .ConfigureAwait(false);
            await using (var update = SitesSql.Command("""
                UPDATE sites.deployments SET status = 'failed', failure_reason = 'interrupted', finished_at = $2 WHERE id = $1 AND status IN ('queued', 'building')
                """, connection, transaction, SitesSql.Uuid(deploymentGuid), SitesSql.Time(now)))
            {
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var before = deployment.Status;
            var ended = deployment with
            {
                Status = Wire.Sites.SiteDeploymentStates.Failed,
                FailureReason = Wire.Functions.FunctionBuildFailures.Interrupted,
                FinishedAt = now,
            };
            await Builds.SiteBuildJob.WriteEventAsync(outbox, audit, connection, transaction, SiteDeploymentBuildChanged.BuildFailed, project.OrganizationId, ended,
                name, before, now, cancellationToken).ConfigureAwait(false);
            failed.Add(ended.Id);
            entries.Add(TenantLogEntry.SiteBuildEnded(projectId, now, name, ended.Id, Wire.Functions.FunctionBuildFailures.Interrupted, null));
            files.DeleteSource(projectId, SiteId.From(siteGuid), ended.Id);
        }

        if (failed.Count > 0)
        {
            await queue.EnqueueAsync(connection, transaction, SitesJobs.DeleteImages, new DeleteSiteImages(projectId, failed),
                new EnqueueOptions { OrganizationId = project.OrganizationId, ProjectId = projectId }, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            tenantLog.Write(entry);
        }

        return failed.Count;
    }

    private async Task<HashSet<Guid>> ActiveAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var ids = new HashSet<Guid>();
        await using (var command = SitesSql.Command("SELECT id FROM sites.deployments WHERE project_id = $1 AND status IN ('queued', 'building', 'ready')", connection,
            transaction, SitesSql.Uuid(projectId.Value)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ids;
    }

    private async Task<HashSet<Guid>> SiteIdsAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var ids = new HashSet<Guid>();
        await using (var command = SitesSql.Command("SELECT id FROM sites.sites WHERE project_id = $1", connection, transaction, SitesSql.Uuid(projectId.Value)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ids;
    }

    private async Task<HashSet<string>> BlobsAsync(ProjectId projectId, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var named = await Deployments.DeploymentStore.BlobsAsync(connection, transaction, siteId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return named;
    }

    private static IEnumerable<string> SafeFolders(string folder) => Directory.Exists(folder) ? Directory.EnumerateDirectories(folder) : [];

    private static IEnumerable<string> SafeFiles(string folder) => Directory.Exists(folder) ? Directory.EnumerateFiles(folder) : [];

    private static IEnumerable<string> SafeFilesDeep(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }) : [];

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Swept the sites folder: {Blobs} blobs, {Folders} folders, {Temps} temporary files, {Sources} source tars; {Stale} stale builds failed")]
    private static partial void LogSwept(ILogger logger, int blobs, int folders, int temps, int sources, int stale);
}
