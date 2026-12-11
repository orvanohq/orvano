using System.Text.Json.Serialization;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>The payload of <c>webhooks.deliver</c>: IDs only; the job reads the rest at send time.</summary>
/// <param name="MessageId">The message.</param>
/// <param name="ProjectId">Its project.</param>
internal sealed record DeliverPayload(WebhookMessageId MessageId, ProjectId ProjectId);

/// <summary>The payload of <c>webhooks.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record WebhookProjectRef(ProjectId ProjectId);

/// <summary>The JSON metadata of the module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DeliverPayload))]
[JsonSerializable(typeof(WebhookProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class WebhooksJsonContext : JsonSerializerContext;

/// <summary>The module's job kinds (spec 0057).</summary>
internal static class WebhookJobs
{
    /// <summary>The most deliveries one process runs at once: half the default <c>Jobs:Concurrency</c> of 8, so a backlog never takes every worker.</summary>
    public const int DeliverConcurrency = 4;

    /// <summary>Hourly, at minute 25.</summary>
    public const int TrimMinute = 25;

    /// <summary>
    /// <c>webhooks.deliver</c> (AC-10, AC-12): one request per message. Five tries cover a database hiccup only; a
    /// receiver's failure is the message's final state, not a retry (feature 63 adds retries). One minute covers the
    /// longest <c>Webhooks:Timeout</c> (30 seconds) and two short transactions.
    /// </summary>
    public static readonly JobDefinition<DeliverPayload> Deliver =
        new("webhooks.deliver", WebhooksJsonContext.Default.DeliverPayload,
            new JobOptions { MaxAttempts = 5, Timeout = TimeSpan.FromMinutes(1), MaxConcurrency = DeliverConcurrency });

    public static readonly JobDefinition<WebhookProjectRef> ForgetProject =
        new("webhooks.forget_project", WebhooksJsonContext.Default.WebhookProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> TrimMessages =
        new("webhooks.messages.trim", WebhooksJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}
