using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites;

/// <summary>The payload of <c>sites.forget_project</c>.</summary>
internal sealed record SitesProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>sites.delete_files</c>: a deleted site's folder.</summary>
internal sealed record DeleteSiteFiles(ProjectId ProjectId, SiteId SiteId);

/// <summary>The payload of <c>sites.run_build</c> (spec 0082, AC-3).</summary>
internal sealed record RunSiteBuild(ProjectId ProjectId, SiteDeploymentId DeploymentId);

/// <summary>The payload of <c>sites.delete_images</c> (spec 0082, AC-6): the deployments whose images go.</summary>
internal sealed record DeleteSiteImages(ProjectId ProjectId, IReadOnlyList<SiteDeploymentId> Deployments);

/// <summary>The payload of <c>sites.rebuild_image</c> (spec 0092, AC-18): a ready Next.js deployment whose image was missing after a restore.</summary>
internal sealed record RebuildSiteImage(ProjectId ProjectId, SiteDeploymentId DeploymentId);

/// <summary>
/// The payload of <c>sites.deploy_push</c> (spec 0087, AC-6): one commit of one branch for one site. No token, ever.
/// <see cref="FromPush"/> is true for a push, which also checks push order by <see cref="ReceivedAt"/>.
/// <see cref="FollowsHead"/> is true for the deploy an opening pull request queues: it deploys the branch's head as it is
/// when the job runs, which <see cref="Commit"/> may no longer be.
/// </summary>
internal sealed record DeploySitePush(ProjectId ProjectId, SiteId SiteId, Guid DeliveryId, long InstallationId, long RepositoryId, string Repository,
    string Branch, string Commit, DateTimeOffset ReceivedAt, string Target, bool FromPush,
    bool FollowsHead = false);

/// <summary>The payload of <c>sites.pull_request</c> (spec 0087, AC-9): one pull request event for one site.</summary>
internal sealed record SitePullRequestEvent(ProjectId ProjectId, SiteId SiteId, Guid DeliveryId, long InstallationId, long RepositoryId, string Repository,
    string Action, int Number, string HeadBranch, string HeadCommit, DateTimeOffset UpdatedAt, DateTimeOffset ReceivedAt);

/// <summary>The payload of <c>sites.branch_deleted</c> (spec 0087, AC-10).</summary>
internal sealed record SiteBranchDeleted(ProjectId ProjectId, SiteId SiteId, long RepositoryId, string Repository, string Branch, DateTimeOffset ReceivedAt);

/// <summary>The payload of <c>sites.pr_comment</c> (spec 0087, AC-11): which comment to bring up to date; the body comes from what the job reads.</summary>
internal sealed record SitePrComment(ProjectId ProjectId, SiteId SiteId, int Number);

/// <summary>The module's job kinds (spec 0076, AC-12; spec 0082 adds the build and the image removal).</summary>
internal static class SitesJobs
{
    /// <summary>The daily sweep, at 04:47 UTC (the Functions trim runs at 04:17).</summary>
    public const string SweepCron = "47 4 * * *";

    public static readonly JobDefinition<SitesProjectRef> ForgetProject =
        new("sites.forget_project", SitesJsonContext.Default.SitesProjectRef, new JobOptions { MaxAttempts = 50 });

    /// <summary>20 tries, the first after 30 seconds, doubling to at most 30 minutes apart; each waits up to 30 seconds for the site's file lock.</summary>
    public static readonly JobDefinition<DeleteSiteFiles> DeleteFiles = new("sites.delete_files", SitesJsonContext.Default.DeleteSiteFiles, new JobOptions
    {
        MaxAttempts = 20,
        Timeout = TimeSpan.FromMinutes(10),
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(30),
    });

    /// <summary>How long a final build or a deleted site waits before its images are removed, so an image a losing try committed goes too.</summary>
    public static readonly TimeSpan ImageRemovalDelay = TimeSpan.FromSeconds(30);

    /// <summary>At most 2 at once per process, 100 tries 20 seconds apart, 45 minutes a try (spec 0082, AC-3).</summary>
    public static readonly JobDefinition<RunSiteBuild> RunBuild = new("sites.run_build", SitesJsonContext.Default.RunSiteBuild, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 100,
        Timeout = TimeSpan.FromMinutes(45),
        FirstRetryDelay = TimeSpan.FromSeconds(20),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(20),
    });

    public static readonly JobDefinition<DeleteSiteImages> DeleteImages = new("sites.delete_images", SitesJsonContext.Default.DeleteSiteImages, new JobOptions
    {
        MaxAttempts = 50,
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(15),
    });

    /// <summary>At most 2 at once per process, 20 tries from 30 seconds doubling to 10 minutes apart, 15 minutes a try (spec 0087, AC-6).</summary>
    public static readonly JobDefinition<DeploySitePush> DeployPush = new("sites.deploy_push", SitesJsonContext.Default.DeploySitePush, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 20,
        Timeout = TimeSpan.FromMinutes(15),
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(10),
    });

    public static readonly JobDefinition<SitePullRequestEvent> PullRequest = new("sites.pull_request", SitesJsonContext.Default.SitePullRequestEvent,
        new JobOptions { MaxAttempts = 20, FirstRetryDelay = TimeSpan.FromSeconds(10), BackoffFactor = 2, MaxRetryDelay = TimeSpan.FromMinutes(10) });

    public static readonly JobDefinition<SiteBranchDeleted> BranchDeleted = new("sites.branch_deleted", SitesJsonContext.Default.SiteBranchDeleted,
        new JobOptions { MaxAttempts = 20, FirstRetryDelay = TimeSpan.FromSeconds(10), BackoffFactor = 2, MaxRetryDelay = TimeSpan.FromMinutes(10) });

    /// <summary>At most 4 at once per process, 8 tries from 30 seconds doubling to 10 minutes apart (spec 0087, AC-11).</summary>
    public static readonly JobDefinition<SitePrComment> PrComment = new("sites.pr_comment", SitesJsonContext.Default.SitePrComment, new JobOptions
    {
        MaxConcurrency = 4,
        MaxAttempts = 8,
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(10),
    });

    /// <summary>The daily preview prune, at 05:17 UTC (spec 0087, AC-13).</summary>
    public const string PruneCron = "17 5 * * *";

    public static readonly JobDefinition<NoPayload> PrunePreviews = new("sites.prune_previews", SitesJsonContext.Default.NoPayload,
        new JobOptions { Timeout = TimeSpan.FromHours(1) });

    /// <summary>
    /// <c>sites.restore_images</c> (spec 0092, AC-18): after an instance restore, finds every Next.js production and alias
    /// deployment whose image the executor no longer holds and queues its rebuild.
    /// </summary>
    public static readonly JobDefinition<NoPayload> RestoreImages = new("sites.restore_images", SitesJsonContext.Default.NoPayload, new JobOptions
    {
        MaxAttempts = 100,
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(30),
    });

    /// <summary><c>sites.rebuild_image</c> (spec 0092, AC-18): builds one Next.js deployment's image again from its kept source.</summary>
    public static readonly JobDefinition<RebuildSiteImage> RebuildImage = new("sites.rebuild_image", SitesJsonContext.Default.RebuildSiteImage, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 100,
        Timeout = TimeSpan.FromMinutes(45),
        FirstRetryDelay = TimeSpan.FromSeconds(20),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(20),
    });

    public static readonly JobDefinition<NoPayload> Sweep = new("sites.sweep", SitesJsonContext.Default.NoPayload, new JobOptions { Timeout = TimeSpan.FromHours(1) });
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SitesProjectRef))]
[JsonSerializable(typeof(DeleteSiteFiles))]
[JsonSerializable(typeof(RunSiteBuild))]
[JsonSerializable(typeof(DeleteSiteImages))]
[JsonSerializable(typeof(RebuildSiteImage))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(DeploySitePush))]
[JsonSerializable(typeof(SitePullRequestEvent))]
[JsonSerializable(typeof(SiteBranchDeleted))]
[JsonSerializable(typeof(SitePrComment))]
internal sealed partial class SitesJsonContext : JsonSerializerContext;
