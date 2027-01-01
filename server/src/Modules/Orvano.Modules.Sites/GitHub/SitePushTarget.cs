using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>
/// Sites' push target (spec 0087, AC-5): finds every site linked to the push's repository through
/// <c>sites.find_github_links</c>, picks each link's target, skips the ones whose previews exclude the branch or whose
/// folder the push does not touch (a tenant log entry each), and queues <c>sites.deploy_push</c> for the rest in the
/// delivery's transaction, at most <c>Sites:GitHub:MaxLinksPerPush</c>.
/// </summary>
internal sealed partial class SitePushTarget(
    IJobQueue queue,
    IProjectDirectory projects,
    ITenantLog tenantLog,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    ILogger<SitePushTarget> logger) : IGitHubPushTarget
{
    public async Task<int> QueueAsync(DbConnection connection, DbTransaction transaction, GitHubPush push, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(push);
        var max = options.Value.GitHub.MaxLinksPerPush;
        var links = await SiteGitHubLinkStore.FindForPushAsync(connection, transaction, push.RepositoryId, push.Branch, cancellationToken).ConfigureAwait(false);
        var organizations = new Dictionary<ProjectId, OrganizationId?>();
        var (queued, taken, past) = (0, 0, 0);
        foreach (var link in links)
        {
            var target = SiteLinkRow.TargetOf(link.ProductionBranch, link.Previews, push.Branch, link.HasPullRequest);
            var skip = target is null ? "previews_off" : !push.Touches(link.Folder) ? $"no change under {(link.Folder.Length == 0 ? "the root" : link.Folder)}" : null;
            if (skip is not null)
            {
                metrics.PushDeploy(SitePushOutcomes.Skipped);
                var name = await SiteNameAsync(connection, transaction, link, cancellationToken).ConfigureAwait(false);
                tenantLog.Write(TenantLogEntry.SitePush(link.ProjectId, push.ReceivedAt, name, push.Repository, push.Branch, push.Commit, null,
                    SitePushOutcomes.Skipped, skip));
                continue;
            }

            if (taken == max)
            {
                past++;
                continue;
            }

            taken++;

            if (!organizations.TryGetValue(link.ProjectId, out var organizationId))
            {
                organizationId = (await projects.FindAsync(link.ProjectId, cancellationToken).ConfigureAwait(false))?.OrganizationId;
                organizations[link.ProjectId] = organizationId;
            }

            var payload = new DeploySitePush(link.ProjectId, link.SiteId, push.DeliveryId, push.InstallationId, push.RepositoryId, push.Repository, push.Branch,
                push.Commit, push.ReceivedAt, target!, FromPush: true);
            var id = await queue.EnqueueAsync((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, SitesJobs.DeployPush, payload,
                new EnqueueOptions { DedupeKey = $"site_deploy_push:{link.SiteId}:{push.DeliveryId}", OrganizationId = organizationId, ProjectId = link.ProjectId },
                cancellationToken).ConfigureAwait(false);
            if (id is not null)
            {
                queued++;
                metrics.PushDeploy(SitePushOutcomes.Queued);
            }
        }

        if (past > 0)
        {
            LogFanOutCapped(logger, push.RepositoryId, past, max);
        }

        return queued;
    }

    /// <summary>The site's name for a log entry, read under its project's wall in the delivery's transaction.</summary>
    internal static async Task<string> SiteNameAsync(DbConnection connection, DbTransaction transaction, SitePushLink link, CancellationToken cancellationToken)
    {
        var (conn, tx) = ((NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        await SitesSql.UseProjectAsync(conn, tx, link.ProjectId, cancellationToken).ConfigureAwait(false);
        await using var command = SitesSql.Command("SELECT name FROM sites.sites WHERE id = $1", conn, tx, SitesSql.Uuid(link.SiteId.Value));
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? link.SiteId.ToString();
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A push to GitHub repository {RepositoryId} matched more site links than Sites:GitHub:MaxLinksPerPush ({Max}); {Skipped} were skipped.")]
    private static partial void LogFanOutCapped(ILogger logger, long repositoryId, int skipped, int max);
}
