using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>
/// Sites' ref target (spec 0087, AC-9, AC-10): queues <c>sites.pull_request</c> for each linked site of a pull request's
/// repository whose previews are not <c>none</c> (a fork's pull request makes nothing but a tenant log entry), and
/// <c>sites.branch_deleted</c> for each linked site of a deleted branch's repository, in the delivery's transaction.
/// </summary>
internal sealed partial class SiteRefTarget(
    IJobQueue queue,
    IProjectDirectory projects,
    ITenantLog tenantLog,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    ILogger<SiteRefTarget> logger) : IGitHubRefTarget
{
    private readonly Dictionary<ProjectId, OrganizationId?> _organizations = [];

    public async Task<int> BranchDeletedAsync(DbConnection connection, DbTransaction transaction, GitHubBranchDeleted deletion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        var max = options.Value.GitHub.MaxLinksPerPush;
        var links = await SiteGitHubLinkStore.FindForPushAsync(connection, transaction, deletion.RepositoryId, deletion.Branch, cancellationToken).ConfigureAwait(false);
        var (queued, taken, past) = (0, 0, 0);
        foreach (var link in links)
        {
            if (taken == max)
            {
                past++;
                continue;
            }

            taken++;

            var id = await queue.EnqueueAsync((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, SitesJobs.BranchDeleted,
                new SiteBranchDeleted(link.ProjectId, link.SiteId, deletion.RepositoryId, deletion.Repository, deletion.Branch, deletion.ReceivedAt),
                new EnqueueOptions
                {
                    DedupeKey = $"site_branch_deleted:{link.SiteId}:{deletion.DeliveryId}",
                    OrganizationId = await OrganizationAsync(link.ProjectId, cancellationToken).ConfigureAwait(false),
                    ProjectId = link.ProjectId,
                }, cancellationToken).ConfigureAwait(false);
            queued += id is null ? 0 : 1;
        }

        if (past > 0)
        {
            LogFanOutCapped(logger, deletion.RepositoryId, past, max);
        }

        return queued;
    }

    public async Task<int> PullRequestAsync(DbConnection connection, DbTransaction transaction, GitHubPullRequest pullRequest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        var max = options.Value.GitHub.MaxLinksPerPush;
        var links = await SiteGitHubLinkStore.FindForPushAsync(connection, transaction, pullRequest.RepositoryId, pullRequest.HeadBranch, cancellationToken)
            .ConfigureAwait(false);
        var (queued, taken, past) = (0, 0, 0);
        foreach (var link in links)
        {
            if (link.Previews == SitePreviews.None)
            {
                continue;
            }

            if (pullRequest.FromFork)
            {
                // AC-9: a stranger's code never builds; no job, no alias, no comment.
                metrics.PushDeploy(SitePushOutcomes.Skipped);
                var name = await SitePushTarget.SiteNameAsync(connection, transaction, link, cancellationToken).ConfigureAwait(false);
                tenantLog.Write(TenantLogEntry.SitePush(link.ProjectId, pullRequest.ReceivedAt, name, pullRequest.Repository, pullRequest.HeadBranch,
                    pullRequest.HeadCommit, pullRequest.Number, "fork", "pull requests from forks are never built"));
                continue;
            }

            if (taken == max)
            {
                past++;
                continue;
            }

            taken++;

            var id = await queue.EnqueueAsync((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, SitesJobs.PullRequest,
                new SitePullRequestEvent(link.ProjectId, link.SiteId, pullRequest.DeliveryId, pullRequest.InstallationId, pullRequest.RepositoryId,
                    pullRequest.Repository, pullRequest.Action, pullRequest.Number, pullRequest.HeadBranch, pullRequest.HeadCommit, pullRequest.UpdatedAt,
                    pullRequest.ReceivedAt),
                new EnqueueOptions
                {
                    DedupeKey = $"site_pull_request:{link.SiteId}:{pullRequest.DeliveryId}",
                    OrganizationId = await OrganizationAsync(link.ProjectId, cancellationToken).ConfigureAwait(false),
                    ProjectId = link.ProjectId,
                }, cancellationToken).ConfigureAwait(false);
            queued += id is null ? 0 : 1;
        }

        if (past > 0)
        {
            LogFanOutCapped(logger, pullRequest.RepositoryId, past, max);
        }

        return queued;
    }

    /// <summary>The project's organization, read once per project in this delivery (the target is scoped to one delivery).</summary>
    private async Task<OrganizationId?> OrganizationAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        if (!_organizations.TryGetValue(projectId, out var organizationId))
        {
            organizationId = (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false))?.OrganizationId;
            _organizations[projectId] = organizationId;
        }

        return organizationId;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A GitHub event of repository {RepositoryId} matched more site links than Sites:GitHub:MaxLinksPerPush ({Max}); {Skipped} were skipped.")]
    private static partial void LogFanOutCapped(ILogger logger, long repositoryId, int skipped, int max);
}

/// <summary>
/// <c>sites.pull_request</c> (spec 0087, AC-9): applies one pull request event to the site's alias for that number under
/// the site row lock, in <c>updated_at</c> order: opens (makes, or clears <c>closed_at</c>) and points it at the head
/// branch's newest ready preview, or closes it; queues a deploy of the branch's head when the pull request opens,
/// and the comment update.
/// </summary>
internal sealed class PullRequestJob(
    SitesDbContext db,
    IProjectDirectory projects,
    IJobQueue queue,
    PreviewAliases aliases,
    RouteCache routes,
    ITenantLog tenantLog,
    TimeProvider time) : IJobHandler<SitePullRequestEvent>
{
    public async Task HandleAsync(JobContext<SitePullRequestEvent> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var e = job.Payload;
        var project = await projects.FindAsync(e.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var organizationId = project.OrganizationId;
        var now = time.GetUtcNow();
        string? outcome;
        string site;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            if (!await projects.HoldAsync(connection, raw, e.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await SitesSql.UseProjectAsync(connection, raw, e.ProjectId, cancellationToken).ConfigureAwait(false);
            var locked = await SiteStore.FindByIdAsync(connection, raw, e.ProjectId, e.SiteId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (locked is null)
            {
                return;
            }

            site = locked.Name;
            var link = await SiteGitHubLinkStore.FindAsync(connection, raw, locked.Id, cancellationToken).ConfigureAwait(false);
            if (link is null || link.RepositoryId != e.RepositoryId || link.Previews == SitePreviews.None)
            {
                outcome = SitePushOutcomes.LinkChanged;
            }
            else
            {
                outcome = await ApplyAsync(connection, raw, organizationId, locked, link, e, now, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            routes.Forget(locked.Name);
        }

        tenantLog.Write(TenantLogEntry.SitePush(e.ProjectId, now, site, e.Repository, e.HeadBranch, e.HeadCommit, e.Number, outcome, null));
    }

    private async Task<string> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction raw, OrganizationId organizationId, SiteRow site, SiteLinkRow link,
        SitePullRequestEvent e, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var alias = await AliasStore.FindPullRequestAsync(connection, raw, site.Id, e.Number, cancellationToken).ConfigureAwait(false);
        if (alias?.EventAt is { } applied && applied >= e.UpdatedAt)
        {
            return "stale_event";
        }

        if (e.Action == "closed")
        {
            if (alias is null)
            {
                // A closed pull request with no alias yet (its opened event is late or still retrying): keep a closed
                // alias with this event's time, so an older opened that runs later ends stale_event instead of opening it.
                // No comment: Orvano never posted one for it.
                var tombstone = new AliasRow(site.Id, AliasLabels.ForPullRequest(e.Number), site.ProjectId, AliasRow.PullRequestKind, e.HeadBranch, e.Number,
                    null, now, e.UpdatedAt, e.InstallationId, e.Repository, null, now, now);
                await AliasStore.InsertAsync(connection, raw, tombstone, cancellationToken).ConfigureAwait(false);
                await aliases.WriteAsync(connection, raw, SiteAliasChanged.Created, organizationId, site.Name, null, tombstone, now, cancellationToken)
                    .ConfigureAwait(false);
                return "closed";
            }

            var closed = alias with
            {
                Branch = e.HeadBranch,
                DeploymentId = null,
                ClosedAt = now,
                EventAt = e.UpdatedAt,
                InstallationId = e.InstallationId,
                Repository = e.Repository,
                UpdatedAt = now,
            };
            await AliasStore.UpdateAsync(connection, raw, closed, cancellationToken).ConfigureAwait(false);
            await aliases.WriteAsync(connection, raw, SiteAliasChanged.Updated, organizationId, site.Name, alias, closed, now, cancellationToken).ConfigureAwait(false);
            await aliases.QueueCommentAsync(connection, raw, organizationId, e.ProjectId, site.Id, e.Number, cancellationToken).ConfigureAwait(false);
            return "closed";
        }

        var production = e.HeadBranch == link.ProductionBranch;
        var ready = production ? null : await DeploymentStore.FindFirstAsync(connection, raw,
            "WHERE d.site_id = $1 AND d.git_branch = $2 AND d.git_repository_id = $3 AND d.git_target = 'preview' AND d.status = 'ready' "
            + "ORDER BY d.git_pushed_at DESC, d.created_at DESC, d.id DESC LIMIT 1",
            cancellationToken, SitesSql.Uuid(site.Id.Value), SitesSql.Text(e.HeadBranch), SitesSql.Long(link.RepositoryId)).ConfigureAwait(false);
        if (alias is null)
        {
            var created = new AliasRow(site.Id, AliasLabels.ForPullRequest(e.Number), site.ProjectId, AliasRow.PullRequestKind, e.HeadBranch, e.Number, ready?.Id,
                null, e.UpdatedAt, e.InstallationId, e.Repository, null, now, now);
            await AliasStore.InsertAsync(connection, raw, created, cancellationToken).ConfigureAwait(false);
            await aliases.WriteAsync(connection, raw, SiteAliasChanged.Created, organizationId, site.Name, null, created, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var opened = alias with
            {
                Branch = e.HeadBranch,
                DeploymentId = ready?.Id,
                ClosedAt = null,
                EventAt = e.UpdatedAt,
                InstallationId = e.InstallationId,
                Repository = e.Repository,
                UpdatedAt = now,
            };
            await AliasStore.UpdateAsync(connection, raw, opened, cancellationToken).ConfigureAwait(false);
            await aliases.WriteAsync(connection, raw, SiteAliasChanged.Updated, organizationId, site.Name, alias, opened, now, cancellationToken).ConfigureAwait(false);
        }

        // A push that came while the alias was closed deployed nothing when previews are only for pull requests. It is on GitHub
        // by now, and every later push sees the alias open, so a deploy of the head as it is after this commit misses none.
        var opens = alias is not { IsOpen: true } || e.Action is "opened" or "reopened";
        if (opens && !production && await NeedsDeployAsync(connection, raw, site, link, e, cancellationToken).ConfigureAwait(false))
        {
            await queue.EnqueueAsync(connection, raw, SitesJobs.DeployPush,
                new DeploySitePush(e.ProjectId, site.Id, e.DeliveryId, e.InstallationId, e.RepositoryId, e.Repository, e.HeadBranch, e.HeadCommit, e.ReceivedAt,
                    SiteDeploymentSources.Preview, FromPush: false, FollowsHead: true),
                new EnqueueOptions { DedupeKey = $"site_deploy_pull_request:{site.Id}:{e.DeliveryId}", OrganizationId = organizationId, ProjectId = e.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }

        await aliases.QueueCommentAsync(connection, raw, organizationId, e.ProjectId, site.Id, e.Number, cancellationToken).ConfigureAwait(false);
        return e.Action;
    }

    /// <summary>
    /// Whether an opening pull request queues a deploy of its head (AC-9): always when previews are only for pull requests
    /// (the job ends when the head is deployed already), else only when the linked repository has no preview of the head
    /// branch made since the link last changed (its production branch or folder may have), since every push deployed by itself.
    /// </summary>
    private static async Task<bool> NeedsDeployAsync(NpgsqlConnection connection, NpgsqlTransaction raw, SiteRow site, SiteLinkRow link, SitePullRequestEvent e,
        CancellationToken cancellationToken)
    {
        if (link.Previews == SitePreviews.PullRequests)
        {
            return true;
        }

        await using var command = SitesSql.Command(
            "SELECT EXISTS (SELECT 1 FROM sites.deployments WHERE site_id = $1 AND git_branch = $2 AND git_repository_id = $3 "
            + "AND git_target = 'preview' AND created_at >= $4)", connection, raw,
            SitesSql.Uuid(site.Id.Value), SitesSql.Text(e.HeadBranch), SitesSql.Long(link.RepositoryId), SitesSql.Time(link.UpdatedAt));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true;
    }
}

/// <summary>
/// <c>sites.branch_deleted</c> (spec 0087, AC-10): deletes the site's branch alias of the deleted branch, unless the
/// deployment it names was pushed after the deletion (a recreated branch keeps its alias).
/// </summary>
internal sealed class BranchDeletedJob(SitesDbContext db, IProjectDirectory projects, PreviewAliases aliases, RouteCache routes, ITenantLog tenantLog,
    TimeProvider time) : IJobHandler<SiteBranchDeleted>
{
    public async Task HandleAsync(JobContext<SiteBranchDeleted> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var e = job.Payload;
        var project = await projects.FindAsync(e.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, e.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await SitesSql.UseProjectAsync(connection, raw, e.ProjectId, cancellationToken).ConfigureAwait(false);
        var site = await SiteStore.FindByIdAsync(connection, raw, e.ProjectId, e.SiteId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        var link = site is null ? null : await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        if (site is null || link is null || link.RepositoryId != e.RepositoryId)
        {
            return;
        }

        var alias = await AliasStore.FindBranchAsync(connection, raw, site.Id, e.Branch, cancellationToken).ConfigureAwait(false);
        if (alias is null)
        {
            return;
        }

        if (alias.DeploymentId is { } named
            && await DeploymentStore.FindAsync(connection, raw, site.Id, named, cancellationToken).ConfigureAwait(false) is { Git: { } git }
            && git.PushedAt >= e.ReceivedAt)
        {
            return;
        }

        await aliases.DeleteAsync(connection, raw, project.OrganizationId, site, a => a.Label == alias.Label, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        routes.Forget(site.Name);
        tenantLog.Write(TenantLogEntry.SitePush(e.ProjectId, now, site.Name, e.Repository, e.Branch, null, null, "branch_deleted", null));
    }
}
