using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Cleanup;

/// <summary>The payload of <c>usage.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record UsageProjectRef(ProjectId ProjectId);

/// <summary>The JSON metadata of the module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(UsageProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class UsageJsonContext : JsonSerializerContext;

/// <summary>The module's job kinds (spec 0084, AC-5, AC-9).</summary>
internal static class UsageJobs
{
    /// <summary>Every 5 minutes.</summary>
    public const string MeasureCron = "*/5 * * * *";

    /// <summary>Daily at 04:23 UTC.</summary>
    public const string TrimCron = "23 4 * * *";

    /// <summary><c>usage.measure</c>: measure every project's users, storage and failing webhooks and domains into <c>usage.gauges</c>.</summary>
    public static readonly JobDefinition<NoPayload> Measure =
        new("usage.measure", UsageJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    /// <summary><c>usage.trim</c>: delete hour rows older than <c>Usage:Retention</c>.</summary>
    public static readonly JobDefinition<NoPayload> Trim =
        new("usage.trim", UsageJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    /// <summary><c>usage.forget_project</c>: delete a deleted project's hour and measured rows.</summary>
    public static readonly JobDefinition<UsageProjectRef> ForgetProject =
        new("usage.forget_project", UsageJsonContext.Default.UsageProjectRef, new JobOptions());
}
