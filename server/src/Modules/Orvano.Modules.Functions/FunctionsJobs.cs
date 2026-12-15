using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions;

/// <summary>The payload of <c>functions.run_build</c>: one build.</summary>
internal sealed record RunBuild(ProjectId ProjectId, BuildId BuildId);

/// <summary>The payload of <c>functions.delete_images</c>: builds whose images leave the executor.</summary>
internal sealed record DeleteImages(ProjectId ProjectId, IReadOnlyList<BuildId> Builds);

/// <summary>The payload of <c>functions.forget_project</c>.</summary>
internal sealed record FunctionsProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>functions.rebuild_image</c> (spec 0092, AC-18): a succeeded build whose image was missing after a restore.</summary>
internal sealed record RebuildImage(ProjectId ProjectId, BuildId BuildId);

/// <summary>The payload of <c>functions.fire_event</c> (spec 0064, AC-7): one firing row, IDs only (AC-19).</summary>
internal sealed record FireEvent(ProjectId ProjectId, Guid FiringId);

/// <summary>The payload of <c>functions.fire_cron</c> (spec 0064, AC-9): the trigger alone; the project comes with the job.</summary>
internal sealed record FireCron(TriggerId TriggerId);

/// <summary>
/// The payload of <c>functions.deploy_push</c> (spec 0066, AC-7, AC-9): one push for one linked function. Never a token.
/// The project comes with the job too.
/// </summary>
internal sealed record DeployPush(
    ProjectId ProjectId,
    FunctionId FunctionId,
    Guid DeliveryId,
    long InstallationId,
    long RepositoryId,
    string Repository,
    string Branch,
    string Commit,
    DateTimeOffset ReceivedAt);

/// <summary>The module's job kinds (spec 0055, AC-7 and AC-13).</summary>
internal static class FunctionsJobs
{
    /// <summary>How long a final build waits before its image is removed, so an image committed by a try that lost a race goes too.</summary>
    public static readonly TimeSpan ImageRemovalDelay = TimeSpan.FromSeconds(30);

    /// <summary>The daily trim, at 04:17 UTC.</summary>
    public const string TrimCron = "17 4 * * *";

    public static readonly JobDefinition<RunBuild> RunBuild = new("functions.run_build", FunctionsJsonContext.Default.RunBuild, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 100,
        Timeout = TimeSpan.FromMinutes(45),
        FirstRetryDelay = TimeSpan.FromSeconds(20),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(20),
    });

    public static readonly JobDefinition<DeleteImages> DeleteImages = new("functions.delete_images", FunctionsJsonContext.Default.DeleteImages, new JobOptions
    {
        MaxAttempts = 50,
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(15),
    });

    public static readonly JobDefinition<FunctionsProjectRef> ForgetProject =
        new("functions.forget_project", FunctionsJsonContext.Default.FunctionsProjectRef, new JobOptions { MaxAttempts = 50 });

    /// <summary>
    /// <c>functions.restore_images</c> (spec 0092, AC-18): after an instance restore, finds every active deployment whose
    /// image the executor no longer holds and queues its rebuild.
    /// </summary>
    public static readonly JobDefinition<NoPayload> RestoreImages = new("functions.restore_images", FunctionsJsonContext.Default.NoPayload, new JobOptions
    {
        MaxAttempts = 100,
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(30),
    });

    /// <summary><c>functions.rebuild_image</c> (spec 0092, AC-18): builds one build's image again from its kept source.</summary>
    public static readonly JobDefinition<RebuildImage> RebuildImage = new("functions.rebuild_image", FunctionsJsonContext.Default.RebuildImage, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 100,
        Timeout = TimeSpan.FromMinutes(45),
        FirstRetryDelay = TimeSpan.FromSeconds(20),
        BackoffFactor = 1,
        MaxRetryDelay = TimeSpan.FromSeconds(20),
    });

    public static readonly JobDefinition<NoPayload> Trim = new("functions.builds.trim", FunctionsJsonContext.Default.NoPayload, new JobOptions());

    /// <summary>Every 10 minutes (spec 0062, AC-15).</summary>
    public const string TrimRunsCron = "*/10 * * * *";

    public static readonly JobDefinition<NoPayload> TrimRuns = new("functions.trim_runs", FunctionsJsonContext.Default.NoPayload, new JobOptions());

    /// <summary>
    /// The fire jobs' options (spec 0064, AC-15, AC-16): 2 at once per process each, a timeout of the executor's longest call plus a
    /// minute, and room for <c>Functions:Triggers:MaxAttempts</c> (at most 20) plus tries after a database failure.
    /// </summary>
    private static JobOptions FireOptions() => new()
    {
        MaxConcurrency = 2,
        MaxAttempts = 25,
        Timeout = TimeSpan.FromMilliseconds(RunOptions.ExecutorMaxTimeoutMs) + TimeSpan.FromMinutes(1),
        FirstRetryDelay = TimeSpan.FromSeconds(5),
        BackoffFactor = 4,
        MaxRetryDelay = TimeSpan.FromMinutes(5),
    };

    public static readonly JobDefinition<FireEvent> FireEvent = new("functions.fire_event", FunctionsJsonContext.Default.FireEvent, FireOptions());

    public static readonly JobDefinition<FireCron> FireCron = new("functions.fire_cron", FunctionsJsonContext.Default.FireCron, FireOptions());

    /// <summary>
    /// <c>functions.deploy_push</c> (spec 0066, AC-9): 2 at once per process, 20 attempts, the first retry after 30 seconds,
    /// doubling to at most 10 minutes apart, 15 minutes a try.
    /// </summary>
    public static readonly JobDefinition<DeployPush> DeployPush = new("functions.deploy_push", FunctionsJsonContext.Default.DeployPush, new JobOptions
    {
        MaxConcurrency = 2,
        MaxAttempts = 20,
        Timeout = TimeSpan.FromMinutes(15),
        FirstRetryDelay = TimeSpan.FromSeconds(30),
        BackoffFactor = 2,
        MaxRetryDelay = TimeSpan.FromMinutes(10),
    });
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RunBuild))]
[JsonSerializable(typeof(DeleteImages))]
[JsonSerializable(typeof(FunctionsProjectRef))]
[JsonSerializable(typeof(RebuildImage))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(FireEvent))]
[JsonSerializable(typeof(FireCron))]
[JsonSerializable(typeof(DeployPush))]
internal sealed partial class FunctionsJsonContext : JsonSerializerContext;
