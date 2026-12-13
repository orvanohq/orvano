using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Cleanup;

/// <summary>The payload of <c>logs.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record LogsProjectRef(ProjectId ProjectId);

/// <summary>The JSON metadata of the module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(LogsProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class LogsJsonContext : JsonSerializerContext;

/// <summary>The module's job kinds (spec 0065, AC-10, AC-11).</summary>
internal static class LogJobs
{
    /// <summary>Hourly, at minute 5.</summary>
    public const string PartitionsCron = "5 * * * *";

    /// <summary><c>logs.partitions</c>: create the coming days' partitions and drop the expired ones, on the owner login.</summary>
    public static readonly JobDefinition<NoPayload> Partitions =
        new("logs.partitions", LogsJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    /// <summary><c>logs.forget_project</c>: delete a deleted project's entries in batches.</summary>
    public static readonly JobDefinition<LogsProjectRef> ForgetProject =
        new("logs.forget_project", LogsJsonContext.Default.LogsProjectRef, new JobOptions());
}
