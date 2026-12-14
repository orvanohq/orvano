using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites;

/// <summary>The payload of <c>sites.forget_project</c>.</summary>
internal sealed record SitesProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>sites.delete_files</c>: a deleted site's folder.</summary>
internal sealed record DeleteSiteFiles(ProjectId ProjectId, SiteId SiteId);

/// <summary>The module's job kinds (spec 0076, AC-12).</summary>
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

    public static readonly JobDefinition<NoPayload> Sweep = new("sites.sweep", SitesJsonContext.Default.NoPayload, new JobOptions { Timeout = TimeSpan.FromHours(1) });
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SitesProjectRef))]
[JsonSerializable(typeof(DeleteSiteFiles))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class SitesJsonContext : JsonSerializerContext;
