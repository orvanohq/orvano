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

    public static readonly JobDefinition<NoPayload> Sweep = new("sites.sweep", SitesJsonContext.Default.NoPayload, new JobOptions { Timeout = TimeSpan.FromHours(1) });
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SitesProjectRef))]
[JsonSerializable(typeof(DeleteSiteFiles))]
[JsonSerializable(typeof(RunSiteBuild))]
[JsonSerializable(typeof(DeleteSiteImages))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class SitesJsonContext : JsonSerializerContext;
