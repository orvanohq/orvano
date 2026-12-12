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

    public static readonly JobDefinition<NoPayload> Trim = new("functions.builds.trim", FunctionsJsonContext.Default.NoPayload, new JobOptions());

    /// <summary>Every 10 minutes (spec 0062, AC-15).</summary>
    public const string TrimRunsCron = "*/10 * * * *";

    public static readonly JobDefinition<NoPayload> TrimRuns = new("functions.trim_runs", FunctionsJsonContext.Default.NoPayload, new JobOptions());
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RunBuild))]
[JsonSerializable(typeof(DeleteImages))]
[JsonSerializable(typeof(FunctionsProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class FunctionsJsonContext : JsonSerializerContext;
