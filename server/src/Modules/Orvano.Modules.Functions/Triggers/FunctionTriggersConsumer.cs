using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Runs;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using EventId = Orvano.Wire.Ids.EventId;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>
/// <c>function_triggers</c> (spec 0064, AC-7, AC-11, AC-12): for each deliverable event of a project, one firing row and one
/// <c>functions.fire_event</c> job per enabled event trigger of that project armed at or before the event whose patterns match, in
/// the consumer's one transaction. A function's own events never fire its own triggers; a firing past the depth cap records a
/// <c>depth_exceeded</c> run instead; a trigger or project past its backlog cap drops the firing and counts it. Database work only,
/// safe to repeat: the unique (trigger, event) key makes a second pass add nothing.
/// </summary>
internal sealed partial class FunctionTriggersConsumer(
    IJobQueue queue,
    IOptions<FunctionsOptions> options,
    FunctionsMetrics metrics,
    TimeProvider time,
    ITenantLog tenantLog,
    IUsageCounter usage,
    ILogger<FunctionTriggersConsumer> logger) : IEventConsumer
{
    public string Name => "function_triggers";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [.. DeliverableEvents.All];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        var settings = options.Value;
        var limits = settings.Triggers;
        var maxDepth = settings.Calls.MaxDepth;

        // A body never larger than a call may carry, so an operator who lowers Calls:MaxBodyBytes lowers this too.
        var maxBody = Math.Min(limits.MaxEventBodyBytes, settings.Calls.MaxBodyBytes);
        var projects = new Dictionary<ProjectId, ProjectTargets>();
        foreach (var recorded in events)
        {
            var envelope = recorded.Event;
            if (!DeliverableEvents.Contains(envelope.Type) || envelope.ProjectId is not { } projectId || envelope.OrganizationId is not { } organizationId)
            {
                continue;
            }

            await FunctionsSql.UseProjectAsync(context.Connection, context.Transaction, projectId, cancellationToken).ConfigureAwait(false);
            if (!projects.TryGetValue(projectId, out var project))
            {
                var rows = await TriggerStore.ListEventTargetsAsync(context.Connection, context.Transaction, projectId, cancellationToken).ConfigureAwait(false);
                var pending = rows.Count == 0
                    ? 0
                    : await TriggerStore.PendingInProjectAsync(context.Connection, context.Transaction, projectId, cancellationToken).ConfigureAwait(false);
                project = new ProjectTargets([.. rows.Select(r => new Target(r, EventPatternSet.FromStored(r.Events)))], pending);
                projects[projectId] = project;
            }

            // AC-7: armed at or before the event, matching, and never the function whose own key wrote the event.
            var author = envelope.Actor.Type == ActorType.Function ? envelope.Actor.Id : null;
            var matching = project.Targets.Where(t => t.Row.ArmedAt <= envelope.OccurredAt
                && t.Patterns.Matches(envelope.Type, envelope.Resource)
                && !string.Equals(author, t.Row.FunctionId.ToString(), StringComparison.Ordinal)).ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            // AC-10, AC-11: one deeper than the function key that wrote the event, else a fresh chain.
            var depth = 1;
            RunId? parent = null;
            if (author is not null && recorded.CallDepth is { } keyDepth && recorded.CallRunId is { } keyRun)
            {
                depth = keyDepth + 1;
                parent = RunId.From(keyRun);
            }
            var now = time.GetUtcNow();
            if (depth > maxDepth)
            {
                foreach (var target in matching)
                {
                    var refused = RunStore.Refusal(projectId, target.Row.FunctionId, null, parent, CallTrigger.Event, target.Row.Id, Math.Min(depth, maxDepth + 1),
                        "depth_exceeded", now);
                    await RunStore.InsertAsync(context.Connection, context.Transaction, refused, cancellationToken).ConfigureAwait(false);

                    // Spec 0065, AC-2. The consumer's transaction commits after this batch; were it to roll back, the events come
                    // again and the refusal is recorded (and logged) again under a new run ID, so the stream may hold a stray run end.
                    RunLogStream.Write(tenantLog, refused);

                    // Spec 0084, AC-2: counted only after this batch commits, so a batch handled again never counts twice.
                    context.AfterCommit(() => RunUsage.Count(usage, refused, time.GetUtcNow()));
                    metrics.TriggerFiring("event", "depth_exceeded");
                    LogDepthExceeded(logger, projectId, target.Row.FunctionId, target.Row.Id, envelope.Id, parent, depth);
                }

                continue;
            }

            if (EventBodies.ServerBody(envelope, maxBody) is not { } built)
            {
                continue;
            }

            var body = Encoding.UTF8.GetString(built.Bytes);
            foreach (var target in matching)
            {
                if (await TriggerStore.HasFiringAsync(context.Connection, context.Transaction, target.Row.Id, envelope.Id, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                if (target.Pending >= limits.MaxPendingPerTrigger || project.Pending >= limits.MaxPendingPerProject)
                {
                    await TriggerStore.AddDroppedAsync(context.Connection, context.Transaction, target.Row.Id, now, cancellationToken).ConfigureAwait(false);
                    metrics.TriggerFiring("event", "dropped");
                    LogDropped(logger, projectId, target.Row.FunctionId, target.Row.Id, envelope.Id);
                    continue;
                }

                var firing = new TriggerFiring(Guid.CreateVersion7(), projectId, target.Row.Id, envelope.Id, envelope.Type, depth, parent, body);
                if (!await TriggerStore.InsertFiringAsync(context.Connection, context.Transaction, firing, now, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                target.Pending++;
                project.Pending++;
                await queue.EnqueueAsync(context.Connection, context.Transaction, FunctionsJobs.FireEvent, new FireEvent(projectId, firing.Id),
                    new EnqueueOptions { OrganizationId = organizationId, ProjectId = projectId }, cancellationToken).ConfigureAwait(false);
                metrics.TriggerFiring("event", "queued");
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Trigger {TriggerId} of function {FunctionId} in project {ProjectId} not fired for event {EventId}: depth {Depth} past the cap, parent run {ParentRunId}")]
    private static partial void LogDepthExceeded(ILogger logger, ProjectId projectId, FunctionId functionId, TriggerId triggerId, EventId eventId, RunId? parentRunId,
        int depth);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Trigger {TriggerId} of function {FunctionId} in project {ProjectId} dropped event {EventId}: too many firings waiting")]
    private static partial void LogDropped(ILogger logger, ProjectId projectId, FunctionId functionId, TriggerId triggerId, EventId eventId);

    private sealed class ProjectTargets(List<Target> targets, long pending)
    {
        public List<Target> Targets { get; } = targets;

        public long Pending { get; set; } = pending;
    }

    private sealed class Target(EventTriggerTarget row, EventPatternSet patterns)
    {
        public EventTriggerTarget Row { get; } = row;

        public EventPatternSet Patterns { get; } = patterns;

        public long Pending { get; set; } = row.Pending;
    }
}
