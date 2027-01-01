using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>
/// Functions' push target (spec 0066, AC-7): finds every link of the push's repository and branch across projects, and
/// queues <c>functions.deploy_push</c> for each one whose folder the push touches, at most
/// <c>Functions:GitHub:MaxLinksPerPush</c>, in the delivery's transaction. A link the push does not touch is skipped
/// with a tenant log entry.
/// </summary>
internal sealed partial class FunctionPushTarget(
    IJobQueue queue,
    IProjectDirectory projects,
    ITenantLog tenantLog,
    FunctionsMetrics metrics,
    IOptions<FunctionsOptions> options,
    ILogger<FunctionPushTarget> logger) : IGitHubPushTarget
{
    public async Task<int> QueueAsync(DbConnection connection, DbTransaction transaction, GitHubPush push, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(push);
        var max = options.Value.GitHub.MaxLinksPerPush;
        var links = await GitHubLinkStore.FindForPushAsync(connection, transaction, push.RepositoryId, push.Branch, cancellationToken).ConfigureAwait(false);
        var organizations = new Dictionary<ProjectId, OrganizationId?>();
        var (queued, taken, past) = (0, 0, 0);
        foreach (var link in links)
        {
            if (!push.Touches(link.Folder))
            {
                metrics.PushDeploy("skipped");
                tenantLog.Write(TenantLogEntry.PushDeploy(link.ProjectId, link.FunctionId, push.ReceivedAt, push.Repository, push.Branch, push.Commit,
                    "skipped", $"no change under {(link.Folder.Length == 0 ? "the root" : link.Folder)}"));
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

            // A project gone or being deleted is left to the job, whose HoldAsync ends it link_changed.
            var payload = new DeployPush(link.ProjectId, link.FunctionId, push.DeliveryId, push.InstallationId, push.RepositoryId, push.Repository, push.Branch,
                push.Commit, push.ReceivedAt);
            var id = await queue.EnqueueAsync((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, FunctionsJobs.DeployPush, payload,
                new EnqueueOptions
                {
                    DedupeKey = $"deploy_push:{link.FunctionId}:{push.DeliveryId}",
                    OrganizationId = organizationId,
                    ProjectId = link.ProjectId,
                }, cancellationToken).ConfigureAwait(false);
            if (id is not null)
            {
                queued++;
                metrics.PushDeploy("queued");
            }
        }

        if (past > 0)
        {
            LogFanOutCapped(logger, push.RepositoryId, past, max);
        }

        return queued;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A push to GitHub repository {RepositoryId} matched more links than Functions:GitHub:MaxLinksPerPush ({Max}); {Skipped} were skipped.")]
    private static partial void LogFanOutCapped(ILogger logger, long repositoryId, int skipped, int max);
}
