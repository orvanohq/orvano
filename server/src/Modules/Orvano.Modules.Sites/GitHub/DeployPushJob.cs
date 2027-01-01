using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Builds;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>The outcomes of a site push deploy (spec 0087, AC-19).</summary>
internal static class SitePushOutcomes
{
    public const string Queued = "queued";
    public const string Skipped = "skipped";
    public const string Superseded = "superseded";
    public const string LinkChanged = "link_changed";
    public const string DuplicateCommit = "duplicate_commit";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>
/// <c>sites.deploy_push</c> (spec 0087, AC-6): checks the link and the order, asks GitHub whether the branch head is still
/// this commit, downloads the commit's archive under the site's file lock, reads the linked folder through
/// <see cref="SiteArchive"/>'s GitHub mode, and inserts the deployment in one transaction: a <c>static</c> one
/// <c>ready</c> (promoted for production, with the alias step for a preview), a <c>nextjs</c> one <c>queued</c> with its
/// build. A refusal for good records a <c>failed</c> deployment; an outage, a rate limit, a busy file lock or a full build
/// cap tries again, and on the last attempt records it <c>failed</c>. Every outcome writes a tenant log entry.
/// </summary>
internal sealed partial class DeployPushJob(
    SitesDbContext db,
    IProjectDirectory projects,
    IGitHubSource github,
    SiteFiles files,
    SiteFileLock fileLock,
    IJobQueue queue,
    IOutboxWriter outbox,
    IAuditWriter audit,
    PreviewAliases aliases,
    RouteCache routes,
    RuntimeImages images,
    ITenantLog tenantLog,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    TimeProvider time,
    ILogger<DeployPushJob> logger) : IJobHandler<DeploySitePush>
{
    private readonly SitesDbContext _db = db;
    private readonly IProjectDirectory _projects = projects;
    private readonly IGitHubSource _github = github;
    private readonly SiteFiles _files = files;
    private readonly SiteFileLock _fileLock = fileLock;
    private readonly IJobQueue _queue = queue;
    private readonly IOutboxWriter _outbox = outbox;
    private readonly IAuditWriter _audit = audit;
    private readonly PreviewAliases _aliases = aliases;
    private readonly RouteCache _routes = routes;
    private readonly RuntimeImages _images = images;
    private readonly IOptions<SitesOptions> _options = options;
    private readonly TimeProvider _time = time;
    private readonly ILogger<DeployPushJob> _logger = logger;

    /// <summary>How long a busy file lock or a full build cap waits before the next try.</summary>
    public static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(30);

    public async Task HandleAsync(JobContext<DeploySitePush> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var push = job.Payload;
        var lastTry = job.Attempt >= SitesJobs.DeployPush.Options.MaxAttempts;
        var project = await _projects.FindAsync(push.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            End(push, "", SitePushOutcomes.LinkChanged, null);
            return;
        }

        var run = new Run(this, push, project.OrganizationId, lastTry, job.Attempt);
        await run.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private void End(DeploySitePush push, string site, string outcome, string? reason)
    {
        metrics.PushDeploy(outcome);
        if (site.Length > 0)
        {
            tenantLog.Write(TenantLogEntry.SitePush(push.ProjectId, _time.GetUtcNow(), site, push.Repository, push.Branch, push.Commit, null, outcome, reason));
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Push deploy for site {SiteId} of project {ProjectId} will try again after {Reason} (attempt {Attempt}).")]
    private static partial void LogRetry(ILogger logger, Guid projectId, Guid siteId, string reason, int attempt);

    /// <summary>One try of the job.</summary>
    private sealed class Run(DeployPushJob owner, DeploySitePush push, OrganizationId organizationId, bool lastTry, int attempt)
    {
        private SitesOptions Settings => owner._options.Value;

        private string _site = "";

        private string _folder = "";

        // For a deploy that follows the head: whether the first check, made before the head is read, is over, and whether
        // the head is no longer the commit of the payload.
        private bool _headAsked;

        private bool _moved;

        public async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            var (site, link, early) = await PrecheckAsync(cancellationToken).ConfigureAwait(false);
            if (early is not null || site is null || link is null)
            {
                owner.End(push, _site, early ?? SitePushOutcomes.LinkChanged, null);
                return;
            }

            _folder = link.Folder;
            _headAsked = true;
            var repository = new GitHubRepositoryRef(push.InstallationId, push.RepositoryId, push.Repository);
            try
            {
                var head = await owner._github.ResolveHeadAsync(repository, push.Branch, cancellationToken).ConfigureAwait(false);
                if (push.FollowsHead && head is not null)
                {
                    _moved = head != push.Commit;
                    push = push with { Commit = head };
                }
                else if (head != push.Commit)
                {
                    owner.End(push, _site, SitePushOutcomes.Superseded, head is null ? "the branch is gone" : "the branch moved past this commit");
                    return;
                }
            }
            catch (GitHubSourceException e) when (e.IsTransient && !lastTry)
            {
                Retry(e.Failure == GitHubSourceFailure.RateLimited ? "rate_limited" : "unavailable", e.RetryAfter);
            }
            catch (GitHubSourceException e)
            {
                await FailAsync(SiteDeploymentSources.SourceUnavailable, UnavailableLine(e.Failure), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (push.FollowsHead)
            {
                // Now the commit is known, one that is there already ends the job before its download.
                (site, link, early) = await PrecheckAsync(cancellationToken).ConfigureAwait(false);
                if (early is not null || site is null || link is null)
                {
                    owner.End(push, _site, early ?? SitePushOutcomes.LinkChanged, null);
                    return;
                }

                _folder = link.Folder;
            }

            await using var held = await owner._fileLock.TryTakeAsync(site.Id, cancellationToken).ConfigureAwait(false);
            if (held is null)
            {
                if (!lastTry)
                {
                    Retry("file_lock", null);
                }

                await FailAsync(FunctionBuildFailures.QueueTimeout, "deployment not made: another upload of the site held its files past the last try",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var (archivePath, archive) = owner._files.CreateTemp("tar.gz");
            try
            {
                await using (archive.ConfigureAwait(false))
                {
                    try
                    {
                        await owner._github.DownloadArchiveAsync(repository, push.Commit, archive, Settings.GitHub.MaxArchiveBytes, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (GitHubSourceException e) when (e.Failure == GitHubSourceFailure.TooLarge)
                    {
                        await FailAsync(FunctionBuildFailures.SourceTooLarge,
                            "deployment not made: the commit's archive is larger than Sites:GitHub:MaxArchiveMb", cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (GitHubSourceException e) when (e.IsTransient && !lastTry)
                    {
                        Retry(e.Failure == GitHubSourceFailure.RateLimited ? "rate_limited" : "unavailable", e.RetryAfter);
                    }
                    catch (GitHubSourceException e)
                    {
                        await FailAsync(SiteDeploymentSources.SourceUnavailable, UnavailableLine(e.Failure), cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    archive.Position = 0;
                    if (site.Framework == SiteFrameworks.NextJsName)
                    {
                        await NextJsAsync(site, link, archive, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await StaticAsync(site, link, archive, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                SiteFiles.TryDelete(archivePath);
            }
        }

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Retry(string reason, TimeSpan? wait)
        {
            LogRetry(owner._logger, push.ProjectId.Value, push.SiteId.Value, reason, attempt);
            var max = SitesJobs.DeployPush.Options.MaxRetryDelay;
            var next = wait ?? BusyWait * Math.Pow(2, Math.Min(attempt - 1, 4));
            throw new JobRetryException(next > max ? max : next);
        }

        /// <summary>Steps 1 and 2 of AC-6 in a short transaction: the site, its link, the target and the order.</summary>
        private async Task<(SiteRow? Site, SiteLinkRow? Link, string? Outcome)> PrecheckAsync(CancellationToken cancellationToken)
        {
            await using var transaction = await owner._db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = SitesSql.Raw(owner._db, transaction);
            if (!await owner._projects.HoldAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return (null, null, SitePushOutcomes.LinkChanged);
            }

            await SitesSql.UseProjectAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
            var site = await SiteStore.FindByIdAsync(connection, raw, push.ProjectId, push.SiteId, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return (null, null, SitePushOutcomes.LinkChanged);
            }

            _site = site.Name;
            var (link, outcome) = await CheckAsync(connection, raw, site, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (site, link, outcome);
        }

        /// <summary>The link and order checks of AC-6 steps 1 and 2, run again in the insert's transaction.</summary>
        private async Task<(SiteLinkRow? Link, string? Outcome)> CheckAsync(NpgsqlConnection connection, NpgsqlTransaction raw, SiteRow site,
            CancellationToken cancellationToken)
        {
            var link = await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
            if (link is null || link.RepositoryId != push.RepositoryId)
            {
                return (link, SitePushOutcomes.LinkChanged);
            }

            var expected = push.Branch == link.ProductionBranch ? SiteDeploymentSources.Production : SiteDeploymentSources.Preview;
            if (expected != push.Target)
            {
                return (link, SitePushOutcomes.LinkChanged);
            }

            if (push.FromPush)
            {
                var open = await AliasStore.OpenPullRequestsAsync(connection, raw, site.Id, push.Branch, cancellationToken).ConfigureAwait(false);
                if (link.TargetOf(push.Branch, open.Count > 0) is null)
                {
                    return (link, SitePushOutcomes.LinkChanged);
                }

                await using var newer = SitesSql.Command(
                    "SELECT EXISTS (SELECT 1 FROM sites.deployments WHERE site_id = $1 AND git_branch = $2 AND git_pushed_at > $3)", connection, raw,
                    SitesSql.Uuid(site.Id.Value), SitesSql.Text(push.Branch), SitesSql.Time(push.ReceivedAt));
                if (await newer.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                {
                    return (link, SitePushOutcomes.Superseded);
                }
            }

            if (push.FollowsHead)
            {
                if (!_headAsked)
                {
                    return (link, null);
                }

                // A failed deploy of the pull request's own commit is made again when it opens; one of a commit that came
                // after it had its try through its own push. As below, one made for another target or before the link last changed
                // is not this preview.
                await using var made = SitesSql.Command("""
                    SELECT EXISTS (SELECT 1 FROM sites.deployments
                                    WHERE site_id = $1 AND git_branch = $2 AND git_repository_id = $3 AND git_commit = $4 AND ($5 OR status <> 'failed')
                                      AND git_target = $6 AND created_at >= $7)
                    """, connection, raw, SitesSql.Uuid(site.Id.Value), SitesSql.Text(push.Branch), SitesSql.Long(push.RepositoryId), SitesSql.Text(push.Commit),
                    SitesSql.Bool(_moved), SitesSql.Text(push.Target), SitesSql.Time(link.UpdatedAt));
                return (link, await made.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true ? SitePushOutcomes.DuplicateCommit : null);
            }

            // The same commit made from another repository, for another target or before the link last changed (its folder may
            // have) is not this deployment.
            var newest = await DeploymentStore.FindFirstAsync(connection, raw,
                "WHERE d.site_id = $1 AND d.git_branch = $2 AND d.git_repository_id = $3 ORDER BY d.git_pushed_at DESC, d.created_at DESC, d.id DESC LIMIT 1",
                cancellationToken, SitesSql.Uuid(site.Id.Value), SitesSql.Text(push.Branch), SitesSql.Long(push.RepositoryId)).ConfigureAwait(false);
            return newest is { Git: { } git } && git.Commit == push.Commit && git.Target == push.Target && newest.CreatedAt >= link.UpdatedAt
                && newest.Status != SiteDeploymentStates.Failed
                ? (link, SitePushOutcomes.DuplicateCommit)
                : (link, null);
        }

        private async Task StaticAsync(SiteRow site, SiteLinkRow link, Stream archive, CancellationToken cancellationToken)
        {
            var uploads = Settings.Uploads;
            HashSet<string> known;
            long storedBefore;
            await using (var transaction = await owner._db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                var (connection, raw) = SitesSql.Raw(owner._db, transaction);
                await SitesSql.UseProjectAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
                known = await DeploymentStore.BlobsAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
                (storedBefore, _) = await DeploymentStore.UsageAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var reader = new SiteArchive(owner._files, push.ProjectId, site.Id, known, storedBefore,
                new ArchiveLimits(long.MaxValue, uploads.MaxSiteBytes, uploads.MaxFiles, uploads.MaxStoredBytesPerProject), dryRun: false);
            var committed = false;
            try
            {
                IReadOnlyList<ArchiveFile> read;
                try
                {
                    read = await reader.ReadGitHubAsync(archive, link.Folder, Settings.GitHub.MaxArchiveInflatedBytes, Settings.GitHub.MaxArchiveEntries,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (Refusal(e) is { } refusal)
                {
                    await FailAsync(refusal.Reason, refusal.Line, cancellationToken).ConfigureAwait(false);
                    return;
                }

                committed = await CommitAsync(site, async (connection, raw, locked) =>
                {
                    var (storedBytes, fileRows) = await DeploymentStore.UsageAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
                    if (storedBytes + reader.NewBytes > uploads.MaxStoredBytesPerProject)
                    {
                        return Refused(SiteDeploymentSources.LimitReached,
                            $"deployment not made: the project's sites would hold more than {uploads.MaxStoredMbPerProject} MiB (Sites:Uploads:MaxStoredMbPerProject)");
                    }

                    if (fileRows + read.Count > uploads.MaxFileRowsPerProject)
                    {
                        return Refused(SiteDeploymentSources.LimitReached,
                            $"deployment not made: the project's deployments would list more than {uploads.MaxFileRowsPerProject} files (Sites:Uploads:MaxFileRowsPerProject)");
                    }

                    var deployment = NewRow(site, reader.Format, read.Count, read.Sum(f => f.Size));
                    await DeploymentStore.InsertAsync(connection, raw, push.ProjectId, deployment, read, reader.NewBlobs, cancellationToken).ConfigureAwait(false);
                    await WriteCreatedAsync(connection, raw, locked, deployment, cancellationToken).ConfigureAwait(false);
                    var now = deployment.CreatedAt;
                    var moved = false;
                    if (push.Target == SiteDeploymentSources.Production)
                    {
                        var after = locked with { Production = deployment.Id, Previous = locked.Production, UpdatedAt = now };
                        await SiteEndpoints.MovePointersAsync(connection, raw, owner._outbox, owner._audit, organizationId, locked, after, SitePointersMoved.Promoted,
                            now, cancellationToken).ConfigureAwait(false);
                        moved = true;
                    }
                    else
                    {
                        moved = await owner._aliases.MoveAsync(connection, raw, organizationId, locked, deployment, now, cancellationToken).ConfigureAwait(false);
                        await owner._aliases.QueueCommentsAsync(connection, raw, organizationId, push.ProjectId, site.Id, push.Branch, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return new Step(SitePushOutcomes.Ready, null, moved) { Archive = reader };
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!committed)
                {
                    reader.DeleteFresh();
                }
            }
        }

        private async Task NextJsAsync(SiteRow site, SiteLinkRow link, Stream archive, CancellationToken cancellationToken)
        {
            var builds = Settings.Builds;
            await using var tar = new SourceTar(owner._files);
            var reader = new SiteArchive(owner._files, push.ProjectId, site.Id, new HashSet<string>(), 0,
                new ArchiveLimits(long.MaxValue, builds.MaxSourceBytes, builds.MaxSourceEntries, long.MaxValue, "Sites:Builds:MaxSourceMb", "Sites:Builds:MaxSourceEntries"),
                dryRun: false, tar);
            try
            {
                await reader.ReadGitHubAsync(archive, link.Folder, Settings.GitHub.MaxArchiveInflatedBytes, Settings.GitHub.MaxArchiveEntries, cancellationToken)
                    .ConfigureAwait(false);
                await tar.FinishAsync(reader.Strip, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (Refusal(e) is { } refusal)
            {
                await FailAsync(refusal.Reason, refusal.Line, cancellationToken).ConfigureAwait(false);
                return;
            }

            await CommitAsync(site, async (connection, raw, locked) =>
            {
                if (!await SourceUpload.HasRoomAsync(connection, raw, push.ProjectId, Settings, cancellationToken).ConfigureAwait(false))
                {
                    return lastTry
                        ? Refused(FunctionBuildFailures.QueueTimeout, "deployment not made: the project had the most active builds allowed (Sites:Builds:MaxActivePerProject)")
                        : new Step(null, "build_limit", false);
                }

                var deployment = NewRow(site, reader.Format, 0, tar.Size) with
                {
                    Kind = SiteFrameworks.NextJsName,
                    Status = SiteDeploymentStates.Queued,
                    BaseImage = owner._images.Reference(SiteFrameworks.NextJs.Runtime!),
                    SourceSha256 = tar.Sha256,
                    PromoteOnReady = push.Target == SiteDeploymentSources.Production,
                };
                await DeploymentStore.InsertAsync(connection, raw, push.ProjectId, deployment, [], [], cancellationToken).ConfigureAwait(false);
                await owner._queue.EnqueueAsync(connection, raw, SitesJobs.RunBuild, new RunSiteBuild(push.ProjectId, deployment.Id),
                    new EnqueueOptions { DedupeKey = $"sites.run_build:{deployment.Id}", OrganizationId = organizationId, ProjectId = push.ProjectId },
                    cancellationToken).ConfigureAwait(false);
                await WriteCreatedAsync(connection, raw, locked, deployment, cancellationToken).ConfigureAwait(false);
                if (push.Target == SiteDeploymentSources.Preview)
                {
                    await owner._aliases.QueueCommentsAsync(connection, raw, organizationId, push.ProjectId, site.Id, push.Branch, cancellationToken)
                        .ConfigureAwait(false);
                }

                tar.Place(push.ProjectId, site.Id, deployment.Id);
                return new Step(SitePushOutcomes.Queued, null, false) { PlacedSource = deployment.Id };
            }, cancellationToken).ConfigureAwait(false);
        }

        private DeploymentRow NewRow(SiteRow site, string format, int fileCount, long totalBytes) =>
            new(SiteDeploymentId.New(), site.Id, format, fileCount, totalBytes, null, ActorType.System, null, owner._time.GetUtcNow())
            {
                ProjectId = push.ProjectId,
                Source = SiteDeploymentSources.GitHub,
                Git = new SiteDeploymentGit(push.Repository, push.Branch, push.Commit, push.ReceivedAt, push.Target),
                GitRepositoryId = push.RepositoryId,
            };

        private async Task WriteCreatedAsync(NpgsqlConnection connection, NpgsqlTransaction raw, SiteRow site, DeploymentRow deployment,
            CancellationToken cancellationToken)
        {
            await owner._outbox.WriteAsync(connection, raw, SiteDeploymentCreated.Definition, organizationId, push.ProjectId, null, deployment.Created(site.Name),
                deployment.CreatedAt, cancellationToken).ConfigureAwait(false);
            await owner._audit.WriteAsync(connection, raw, new AuditEntry(SiteDeploymentCreated.Type, "site_deployment", deployment.Id.ToString(),
                AuditDiff.Of(null, [("site", site.Name), .. deployment.Fields()]), organizationId, push.ProjectId, deployment.CreatedAt), cancellationToken)
                .ConfigureAwait(false);
        }

        private sealed record Step(string? Outcome, string? RetryReason, bool Moved)
        {
            public string? FailReason { get; init; }

            public string? FailLine { get; init; }

            public SiteDeploymentId? PlacedSource { get; init; }

            public SiteArchive? Archive { get; init; }
        }

        private static Step Refused(string reason, string line) => new(null, null, false) { FailReason = reason, FailLine = line };

        /// <summary>
        /// Step 5 of AC-6: one transaction in the module's lock order (the caller holds the file lock): the project held, the
        /// site row locked, the quota lock, the checks again, the cap, then <paramref name="insert"/>. Answers whether it committed.
        /// </summary>
        private async Task<bool> CommitAsync(SiteRow site, Func<NpgsqlConnection, NpgsqlTransaction, SiteRow, Task<Step>> insert,
            CancellationToken cancellationToken)
        {
            Step step;
            await using (var transaction = await owner._db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                var (connection, raw) = SitesSql.Raw(owner._db, transaction);
                var locked = await LockAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                if (locked is null)
                {
                    owner.End(push, _site, SitePushOutcomes.LinkChanged, null);
                    return false;
                }

                var (link, outcome) = await CheckAsync(connection, raw, locked, cancellationToken).ConfigureAwait(false);
                if (outcome is not null)
                {
                    owner.End(push, _site, outcome, null);
                    return false;
                }

                await SitesSql.LockQuotaAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
                var count = await DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
                if (link!.Folder != _folder)
                {
                    step = lastTry
                        ? Refused(FunctionBuildFailures.QueueTimeout, "deployment not made: the linked folder changed during the last try")
                        : new Step(null, "folder_changed", false);
                }
                else if (count >= Cap())
                {
                    step = Refused(SiteDeploymentSources.LimitReached, string.Create(CultureInfo.InvariantCulture,
                        $"deployment not made: the site holds {count} deployments; {(push.Target == SiteDeploymentSources.Preview ? "previews may use 90 % of " : "")}Sites:Deployments:MaxPerSite ({Settings.Deployments.MaxPerSite})"));
                }
                else
                {
                    step = await insert(connection, raw, locked).ConfigureAwait(false);
                }

                if (step.Outcome is not null)
                {
                    try
                    {
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        // Only a commit Postgres refused takes the files with it; any other may have gone through.
                        if (!CommitFailure.ProvesRollback(exception))
                        {
                            step.Archive?.KeepFresh();
                        }
                        else if (step.PlacedSource is { } placed)
                        {
                            owner._files.DeleteSource(push.ProjectId, site.Id, placed);
                        }

                        throw;
                    }

                    if (step.Moved)
                    {
                        owner._routes.Forget(site.Name);
                    }

                    owner.End(push, _site, step.Outcome, null);
                    return true;
                }
            }

            if (step.RetryReason is { } retry)
            {
                Retry(retry, null);
            }

            await FailAsync(step.FailReason!, step.FailLine!, cancellationToken).ConfigureAwait(false);
            return false;
        }

        private async Task<SiteRow?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction raw, CancellationToken cancellationToken)
        {
            if (!await owner._projects.HoldAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            await SitesSql.UseProjectAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
            return await SiteStore.FindByIdAsync(connection, raw, push.ProjectId, push.SiteId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        }

        /// <summary>A preview counts as at the cap at 90 % of <c>Sites:Deployments:MaxPerSite</c>, so previews never use up production's room.</summary>
        private long Cap() => push.Target == SiteDeploymentSources.Preview ? Settings.Deployments.MaxPerSite * 9L / 10 : Settings.Deployments.MaxPerSite;

        /// <summary>
        /// Records the deployment <c>failed</c> with <paramref name="reason"/> and one <c>system</c> line (AC-6): no file,
        /// no blob, no source; <c>site_deployment.created</c> and <c>site_deployment.build_failed</c> in one transaction.
        /// A site at the hard cap records nothing more.
        /// </summary>
        private async Task FailAsync(string reason, string line, CancellationToken cancellationToken)
        {
            await using var transaction = await owner._db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = SitesSql.Raw(owner._db, transaction);
            var site = await LockAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                owner.End(push, _site, SitePushOutcomes.LinkChanged, null);
                return;
            }

            // The same link and order checks as a success: a push superseded or relinked meanwhile records no failure.
            var (link, outcome) = await CheckAsync(connection, raw, site, cancellationToken).ConfigureAwait(false);
            if (outcome is not null)
            {
                owner.End(push, _site, outcome, null);
                return;
            }

            if (link!.Folder != _folder && !lastTry)
            {
                // What failed was the folder the link no longer names.
                Retry("folder_changed", null);
            }

            await SitesSql.LockQuotaAsync(connection, raw, push.ProjectId, cancellationToken).ConfigureAwait(false);
            if (await DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false) < Settings.Deployments.MaxPerSite)
            {
                var now = owner._time.GetUtcNow();
                var failed = NewRow(site, "tar_gz", 0, 0) with
                {
                    Kind = site.Framework,
                    Status = SiteDeploymentStates.Failed,
                    FailureReason = reason,
                    FinishedAt = now,
                };
                await DeploymentStore.InsertAsync(connection, raw, push.ProjectId, failed, [], [], cancellationToken).ConfigureAwait(false);
                await WriteCreatedAsync(connection, raw, site, failed, cancellationToken).ConfigureAwait(false);
                await SiteBuildJob.WriteEventAsync(owner._outbox, owner._audit, connection, raw, SiteDeploymentBuildChanged.BuildFailed, organizationId, failed,
                    site.Name, SiteDeploymentStates.Queued, now, cancellationToken).ConfigureAwait(false);
                await SiteBuildLogs.AppendAsync(connection, raw, failed, [new PendingSiteLine(FunctionBuildLogSource.System, line)],
                    Settings.Builds.MaxLogBytes, now, cancellationToken).ConfigureAwait(false);
                if (push.Target == SiteDeploymentSources.Preview)
                {
                    await owner._aliases.QueueCommentsAsync(connection, raw, organizationId, push.ProjectId, site.Id, push.Branch, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            owner.End(push, _site, SitePushOutcomes.Failed, reason);
        }

        private static (string Reason, string Line)? Refusal(Exception exception) => exception switch
        {
            SiteArchiveTooLargeException e => (FunctionBuildFailures.SourceTooLarge, $"deployment not made: {e.Message}"),
            SiteStorageFullException e => (SiteDeploymentSources.LimitReached, $"deployment not made: {e.Message}"),
            SiteArchiveRefusedException e => (FunctionBuildFailures.SourceInvalid, $"deployment not made: {e.Message}"),
            InvalidDataException => (FunctionBuildFailures.SourceInvalid, "deployment not made: the commit's archive is not a readable gzip tar"),
            _ => null,
        };

        private static string UnavailableLine(GitHubSourceFailure failure) => failure switch
        {
            GitHubSourceFailure.NotConfigured => "deployment not made: this instance has no GitHub App",
            GitHubSourceFailure.NotFound => "deployment not made: GitHub did not find the repository or commit; the App may no longer be installed on it",
            GitHubSourceFailure.Forbidden => "deployment not made: GitHub refused the App access to the repository",
            GitHubSourceFailure.RateLimited => "deployment not made: GitHub's rate limit held past the last try",
            _ => "deployment not made: GitHub could not be reached in time",
        };
    }
}
