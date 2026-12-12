using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// <c>webhooks</c> (spec 0057, "Consume"; spec 0058): for each deliverable event of a project, one open message per
/// enabled endpoint of that project made at or before the event whose patterns match, and one <c>webhooks.deliver</c>
/// lane per endpoint that got a message, all in the consumer's one transaction; for <c>project.deleted</c>,
/// <c>webhooks.forget_project</c>. Database work only, safe to repeat: the unique (endpoint, event) key makes a second
/// pass insert nothing and queue nothing.
/// </summary>
internal sealed class WebhooksConsumer(IJobQueue queue, IOptions<WebhooksOptions> options, WebhooksMetrics metrics, TimeProvider time) : IEventConsumer
{
    public string Name => "webhooks";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [.. DeliverableEvents.All, ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        var endpoints = new Dictionary<ProjectId, List<Target>>();
        var lanes = new Dictionary<WebhookId, (ProjectId Project, OrganizationId? Organization)>();
        foreach (var recorded in events)
        {
            var envelope = recorded.Event;
            if (envelope.Type == ProjectDeleted.Type)
            {
                var deleted = envelope.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                    ?? throw new InvalidOperationException($"The event {envelope.Id} has no project.deleted payload.");
                endpoints.Remove(deleted.ProjectId);
                foreach (var lane in lanes.Where(l => l.Value.Project == deleted.ProjectId).Select(l => l.Key).ToList())
                {
                    lanes.Remove(lane);
                }

                await queue.EnqueueAsync(context.Connection, context.Transaction, WebhookJobs.ForgetProject, new WebhookProjectRef(deleted.ProjectId),
                    new EnqueueOptions { DedupeKey = $"webhooks.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!DeliverableEvents.Contains(envelope.Type) || envelope.ProjectId is not { } projectId)
            {
                continue;
            }

            await WebhooksSql.UseProjectAsync(context.Connection, context.Transaction, projectId, cancellationToken).ConfigureAwait(false);
            if (!endpoints.TryGetValue(projectId, out var targets))
            {
                var rows = await WebhookStore.ListEnabledAsync(context.Connection, context.Transaction, projectId, cancellationToken).ConfigureAwait(false);
                targets = [.. rows.Select(r => new Target(r.Webhook, EventPatternSet.FromStored(r.Webhook.Events), r.Pending))];
                endpoints[projectId] = targets;
            }

            var matching = targets.Where(t => t.Webhook.CreatedAt <= envelope.OccurredAt && t.Patterns.Matches(envelope.Type, envelope.Resource)).ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            if (EventBodies.ServerBody(envelope, options.Value.MaxBodyBytes) is not { } built)
            {
                continue;
            }

            var body = Encoding.UTF8.GetString(built.Bytes);
            var now = time.GetUtcNow();
            foreach (var target in matching)
            {
                var backlog = target.Pending >= options.Value.MaxPendingPerEndpoint ? DeliveryOutcome.Backlog : null;
                var id = WebhookMessageId.New();
                var inserted = await MessageStore.InsertAsync(context.Connection, context.Transaction, projectId, id, target.Webhook.Id, envelope.Id,
                    envelope.Type, body, now, backlog, test: false, cancellationToken).ConfigureAwait(false);
                if (!inserted)
                {
                    continue;
                }

                if (backlog is not null)
                {
                    metrics.Finished(backlog);
                    continue;
                }

                target.Pending++;
                lanes[target.Webhook.Id] = (projectId, envelope.OrganizationId);
            }
        }

        foreach (var (webhookId, (projectId, organizationId)) in lanes)
        {
            await WebhookJobs.WakeAsync(queue, context.Connection, context.Transaction, webhookId, projectId, organizationId, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class Target(StoredWebhook webhook, EventPatternSet patterns, int pending)
    {
        public StoredWebhook Webhook { get; } = webhook;

        public EventPatternSet Patterns { get; } = patterns;

        public int Pending { get; set; } = pending;
    }
}
