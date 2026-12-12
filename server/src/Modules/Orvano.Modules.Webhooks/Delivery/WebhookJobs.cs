using System.Globalization;
using System.Text.Json.Serialization;
using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>The payload of <c>webhooks.deliver</c>: the endpoint whose lane runs (spec 0058, AC-4).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="ProjectId">Its project.</param>
internal sealed record DeliverPayload(WebhookId WebhookId, ProjectId ProjectId);

/// <summary>The payload of <c>webhooks.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record WebhookProjectRef(ProjectId ProjectId);

/// <summary>The payload of <c>webhooks.notify_disabled</c> (spec 0058, AC-14).</summary>
/// <param name="WebhookId">The endpoint that turned itself off.</param>
/// <param name="ProjectId">Its project.</param>
/// <param name="DisabledAt">When it turned off; a later off of the same endpoint is another notice.</param>
/// <param name="LastError">The error of the try that turned it off.</param>
internal sealed record NotifyDisabledPayload(WebhookId WebhookId, ProjectId ProjectId, DateTimeOffset DisabledAt, string? LastError);

/// <summary>The JSON metadata of the module's job payloads and the log's header lists.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DeliverPayload))]
[JsonSerializable(typeof(WebhookProjectRef))]
[JsonSerializable(typeof(NotifyDisabledPayload))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(List<HeaderEntry>))]
internal sealed partial class WebhooksJsonContext : JsonSerializerContext;

/// <summary>The module's job kinds (spec 0057, spec 0058).</summary>
internal static class WebhookJobs
{
    /// <summary>The most lanes one process runs at once: half the default <c>Jobs:Concurrency</c> of 8, so busy endpoints never take every worker.</summary>
    public const int DeliverConcurrency = 4;

    /// <summary>Hourly, at minute 25.</summary>
    public const int TrimMinute = 25;

    /// <summary>The most messages one lane sends before it gives its slot back (AC-4).</summary>
    public const int LaneMaxSends = 50;

    /// <summary>The longest one lane keeps sending before it gives its slot back (AC-4).</summary>
    public static readonly TimeSpan LaneBudget = TimeSpan.FromSeconds(60);

    /// <summary>What a lease lasts beyond <c>Webhooks:Timeout</c>: the record step and a slow database (AC-5).</summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(60);

    /// <summary>The step a retry's wake up is rounded up to, so retries due close together share one job.</summary>
    public static readonly TimeSpan WakeStep = TimeSpan.FromSeconds(10);

    /// <summary>How often the sweep restarts stranded lanes, as a cron line (AC-5).</summary>
    public const string DispatchCron = "*/5 * * * *";

    /// <summary>
    /// <c>webhooks.deliver</c> (AC-4): one endpoint's lane. Five tries cover a database hiccup only; a receiver's failure
    /// is a retry row, not a job retry. Its time covers the lane budget, the longest <c>Webhooks:Timeout</c> (30
    /// seconds) and the lease margin.
    /// </summary>
    public static readonly JobDefinition<DeliverPayload> Deliver =
        new("webhooks.deliver", WebhooksJsonContext.Default.DeliverPayload,
            new JobOptions { MaxAttempts = 5, Timeout = LaneBudget + TimeSpan.FromSeconds(30) + LeaseMargin, MaxConcurrency = DeliverConcurrency });

    public static readonly JobDefinition<WebhookProjectRef> ForgetProject =
        new("webhooks.forget_project", WebhooksJsonContext.Default.WebhookProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> TrimMessages =
        new("webhooks.messages.trim", WebhooksJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    /// <summary><c>webhooks.dispatch</c> (AC-5): every 5 minutes, a lane for each endpoint whose due work has no live holder.</summary>
    public static readonly JobDefinition<NoPayload> Dispatch =
        new("webhooks.dispatch", WebhooksJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    /// <summary><c>webhooks.notify_disabled</c> (AC-14): the emails to the organization's admins.</summary>
    public static readonly JobDefinition<NotifyDisabledPayload> NotifyDisabled =
        new("webhooks.notify_disabled", WebhooksJsonContext.Default.NotifyDisabledPayload, new JobOptions());

    /// <summary>Queues a lane for <paramref name="webhookId"/> now, with no dedupe key, so a wake up is never lost to a running job's key.</summary>
    public static Task WakeAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, WebhookId webhookId, ProjectId projectId,
        OrganizationId? organizationId, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, Deliver, new DeliverPayload(webhookId, projectId),
            new EnqueueOptions { OrganizationId = organizationId, ProjectId = projectId }, cancellationToken);

    /// <summary>
    /// Queues a lane for a retry due at <paramref name="dueAt"/>: at the next <see cref="WakeStep"/> mark at or after it,
    /// keyed by that mark, so retries of one endpoint due in the same step share one job.
    /// </summary>
    public static Task WakeLaterAsync(IJobQueue queue, NpgsqlConnection connection, NpgsqlTransaction transaction, WebhookId webhookId, ProjectId projectId,
        OrganizationId? organizationId, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        var step = (long)WakeStep.TotalSeconds;
        var seconds = dueAt.ToUnixTimeSeconds();
        if (dueAt > DateTimeOffset.FromUnixTimeSeconds(seconds))
        {
            seconds++;
        }

        var mark = (seconds + step - 1) / step * step;
        return queue.EnqueueAsync(connection, transaction, Deliver, new DeliverPayload(webhookId, projectId),
            new EnqueueOptions
            {
                RunAt = DateTimeOffset.FromUnixTimeSeconds(mark),
                DedupeKey = string.Create(CultureInfo.InvariantCulture, $"webhooks.deliver:{webhookId}:{mark}"),
                OrganizationId = organizationId,
                ProjectId = projectId,
            },
            cancellationToken);
    }
}
