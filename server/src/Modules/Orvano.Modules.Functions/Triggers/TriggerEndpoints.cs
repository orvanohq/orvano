using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Scheduling;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Triggers;

/// <summary>
/// The trigger endpoints (spec 0064, AC-1 to AC-6): <c>function_trigger.create|list|get|update|delete</c> under
/// <c>/v1/functions/{function}/triggers</c>, all <c>management</c> in the caller's project.
/// </summary>
internal static class TriggerEndpoints
{
    private const string ListTool = """
        List a function's triggers, oldest first. Each is an event trigger (events: the event patterns that run the function, such as db.default.orders.created or user.*) or a cron trigger (cron: a 5 field cron line, time_zone: its IANA zone, next_run_at: when it runs next), with enabled, description, dropped_firings (event firings dropped because too many were waiting) and last_run (the newest run's id, outcome and started_at; read its logs with get_function_logs).
        """;

    private const string CreateTool = """
        Add a trigger to a function, so it runs by itself. kind event: events is 1 to 20 event patterns, the same as a webhook's (db.<database>.<table>.created|updated|deleted, user.created, storage.file.*, * for every event); the function gets a POST / with the event as JSON (id, type, resource, project_id, actor, occurred_at, payload) and the headers Orvano-Trigger: event and Orvano-Event-Id, and fires only for events after the trigger was made. kind cron: cron is a 5 field cron line such as 0 9 * * * and time_zone an IANA zone (default UTC); the function gets a POST / with {trigger_id, cron, time_zone, fired_at}. A run is at least once, so a function should dedupe by Orvano-Event-Id. A function's own writes never fire its own triggers, and chains of functions stop at depth 5. A function holds at most 10 triggers and a project 20 cron triggers. Needs an agent token with the admin scope.
        """;

    private const string UpdateTool = """
        Change a function's trigger: events (an event trigger's whole new pattern list), cron and time_zone (a cron trigger's), description, or enabled (turn it off or on; turned on again, it does not fire for events that happened while it was off). Its kind never changes. Changing events, cron or time_zone needs an agent token with the admin scope.
        """;

    private const string DeleteTool = """
        Delete a function's trigger by its ID (trg_...). Its queued firings and its schedule go with it; its past runs stay.
        """;

    public static void Map(RouteGroupBuilder functions)
    {
        functions.MapPost("/{function}/triggers", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_trigger.create")
            .WithSummary("Add an event trigger (event patterns) or a cron trigger (a cron line and time zone) to a function, so it runs by itself.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.TriggerLimitReached,
                FunctionsErrors.TriggerEventPatternInvalid, FunctionsErrors.TriggerCronInvalid, FunctionsErrors.TriggerTimeZoneInvalid,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("create_function_trigger", "Add a function trigger", CreateTool);

        functions.MapGet("/{function}/triggers", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_trigger.list")
            .WithSummary("List a function's triggers, oldest first, each with its next run time and newest run.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound)
            .McpTool("list_function_triggers", "List function triggers", ListTool);

        functions.MapGet("/{function}/triggers/{trigger}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_trigger.get")
            .WithSummary("Get one of a function's triggers by ID.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.TriggerNotFound);

        functions.MapPatch("/{function}/triggers/{trigger}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_trigger.update")
            .WithSummary("Change a trigger's event patterns, cron line, time zone, description, or turn it on or off. Its kind never changes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.TriggerNotFound,
                FunctionsErrors.TriggerEventPatternInvalid, FunctionsErrors.TriggerCronInvalid, FunctionsErrors.TriggerTimeZoneInvalid,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("update_function_trigger", "Change a function trigger", UpdateTool);

        functions.MapDelete("/{function}/triggers/{trigger}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_trigger.delete")
            .WithSummary("Delete a trigger with its queued firings and its schedule. Its past runs stay.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.TriggerNotFound,
                AccessErrors.CsrfFailed)
            .McpTool("delete_function_trigger", "Delete a function trigger", DeleteTool, destructive: true);
    }

    private static async Task<Results<Created<FunctionTrigger>, ProblemResult>> CreateAsync(
        [FromRoute(Name = "function")] string name,
        CreateTriggerRequest request,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IScheduler scheduler,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var errors = new List<FieldError>();
        var isEvent = request.Kind == TriggerRow.EventKind;
        var isCron = request.Kind == TriggerRow.CronKind;
        if (!isEvent && !isCron)
        {
            errors.Add(new FieldError("body", "kind", "invalid_value", "kind is event or cron."));
        }

        if (isEvent)
        {
            NotAllowed(errors, request.Cron is not null, "cron", "an event trigger");
            NotAllowed(errors, request.TimeZone is not null, "time_zone", "an event trigger");
            if (request.Events is null)
            {
                errors.Add(new FieldError("body", "events", "required", "An event trigger needs events: 1 to 20 event patterns."));
            }
        }
        else if (isCron)
        {
            NotAllowed(errors, request.Events is not null, "events", "a cron trigger");
            if (request.Cron is null)
            {
                errors.Add(new FieldError("body", "cron", "required", "A cron trigger needs cron: a 5 field cron line, such as 0 9 * * *."));
            }
        }

        TriggerRules.Description(request.Description, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        IReadOnlyList<string>? events = null;
        string? cron = null;
        string? zone = null;
        if (isEvent)
        {
            var (parsed, problem) = TriggerRules.Events(request.Events);
            if (problem is not null)
            {
                return problem;
            }

            events = parsed;
        }
        else
        {
            var (schedule, problem) = TriggerRules.Cron(request.Cron!, request.TimeZone ?? "UTC", now);
            if (problem is not null)
            {
                return problem;
            }

            cron = schedule!.Cron;
            zone = request.TimeZone ?? "UTC";
        }

        if (TriggerRules.IsAgentUnderRules(tenant, http))
        {
            return TriggerRules.AdminRequired("Making a trigger runs the function by itself");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        await FunctionsSql.LockTriggersAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var limits = options.Value.Triggers;
        var (perFunction, perProject, perCron) = await TriggerStore.CountAsync(connection, raw, projectId, function.Id, cancellationToken).ConfigureAwait(false);
        if (perFunction >= limits.MaxPerFunction)
        {
            return FunctionsErrors.TriggerLimitReached.Problem(
                $"The function '{function.Name}' already holds {limits.MaxPerFunction} triggers, the most this instance allows (Functions:Triggers:MaxPerFunction).");
        }

        if (perProject >= limits.MaxPerProject)
        {
            return FunctionsErrors.TriggerLimitReached.Problem(
                $"The project already holds {limits.MaxPerProject} triggers, the most this instance allows (Functions:Triggers:MaxPerProject).");
        }

        if (isCron && perCron >= limits.MaxCronPerProject)
        {
            return FunctionsErrors.TriggerLimitReached.Problem(
                $"The project already holds {limits.MaxCronPerProject} cron triggers, the most this instance allows (Functions:Triggers:MaxCronPerProject).");
        }

        var trigger = new TriggerRow(TriggerId.New(), projectId, function.Id, function.Name, request.Kind!, events, cron, zone, request.Description,
            request.Enabled ?? true, now, 0, now, now);
        await TriggerStore.InsertAsync(connection, raw, trigger, cancellationToken).ConfigureAwait(false);
        if (trigger.IsCron)
        {
            await TriggerSchedules.UpsertAsync(scheduler, connection, raw, trigger, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, FunctionTriggerChanged.Created, tenant.OrganizationId, projectId, null, trigger.Changed([]), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionTriggerChanged.CreatedType, "function_trigger", trigger.Id.ToString(),
            AuditDiff.Of(null, trigger.Fields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/functions/{function.Name}/triggers/{trigger.Id}", trigger.ToWire(now, null));
    }

    private static async Task<Results<Ok<FunctionTriggerList>, ProblemResult>> ListAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var triggers = await TriggerStore.ListAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
        var lastRuns = await TriggerStore.LastRunsAsync(connection, raw, [.. triggers.Select(t => t.Id)], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new FunctionTriggerList([.. triggers.Select(t => t.ToWire(now, lastRuns.GetValueOrDefault(t.Id)))]));
    }

    private static async Task<Results<Ok<FunctionTrigger>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "trigger")] TriggerId triggerId,
        FunctionsDbContext db,
        ITenantContext tenant,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var trigger = await TriggerStore.FindAsync(connection, raw, function.Id, triggerId, cancellationToken).ConfigureAwait(false);
        if (trigger is null)
        {
            return NotFound(function.Name, triggerId);
        }

        var lastRuns = await TriggerStore.LastRunsAsync(connection, raw, [trigger.Id], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(trigger.ToWire(now, lastRuns.GetValueOrDefault(trigger.Id)));
    }

    private static async Task<Results<Ok<FunctionTrigger>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "trigger")] TriggerId triggerId,
        UpdateTriggerRequest request,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IScheduler scheduler,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var errors = new List<FieldError>();
        if (request.Kind.HasValue)
        {
            errors.Add(new FieldError("body", "kind", "not_allowed", "A trigger's kind never changes. Delete it and add a new one."));
        }

        Required(errors, request.Events.HasValue && request.Events.Value is null, "events");
        Required(errors, request.Cron.HasValue && request.Cron.Value is null, "cron");
        Required(errors, request.TimeZone.HasValue && request.TimeZone.Value is null, "time_zone");
        Required(errors, request.Enabled.HasValue && request.Enabled.Value is null, "enabled");
        if (request.Description.HasValue)
        {
            TriggerRules.Description(request.Description.Value, errors);
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var trigger = await TriggerStore.FindAsync(connection, raw, function.Id, triggerId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (trigger is null)
        {
            return NotFound(function.Name, triggerId);
        }

        if (trigger.IsCron)
        {
            NotAllowed(errors, request.Events.HasValue, "events", "a cron trigger");
        }
        else
        {
            NotAllowed(errors, request.Cron.HasValue, "cron", "an event trigger");
            NotAllowed(errors, request.TimeZone.HasValue, "time_zone", "an event trigger");
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var events = trigger.Events;
        if (request.Events.HasValue)
        {
            var (parsed, problem) = TriggerRules.Events(request.Events.Value);
            if (problem is not null)
            {
                return problem;
            }

            events = parsed;
        }

        var cron = trigger.Cron;
        var zone = trigger.TimeZone;
        if (trigger.IsCron && (request.Cron.HasValue || request.TimeZone.HasValue))
        {
            var (schedule, problem) = TriggerRules.Cron(request.Cron.HasValue ? request.Cron.Value! : trigger.Cron!,
                request.TimeZone.HasValue ? request.TimeZone.Value! : trigger.TimeZone!, now);
            if (problem is not null)
            {
                return problem;
            }

            cron = schedule!.Cron;
            zone = request.TimeZone.HasValue ? request.TimeZone.Value! : trigger.TimeZone;
        }

        var enabled = request.Enabled.HasValue ? request.Enabled.Value!.Value : trigger.Enabled;
        var description = request.Description.HasValue ? request.Description.Value : trigger.Description;
        var eventsChanged = !SameList(trigger.Events, events);
        var whenChanged = cron != trigger.Cron || zone != trigger.TimeZone;
        if ((eventsChanged || whenChanged) && TriggerRules.IsAgentUnderRules(tenant, http))
        {
            return TriggerRules.AdminRequired("This change makes the trigger fire on other events or at other times");
        }

        var updated = trigger with
        {
            Events = events,
            Cron = cron,
            TimeZone = zone,
            Description = description,
            Enabled = enabled,
        };
        var before = trigger.Fields();
        var after = updated.Fields();
        var changed = Enumerable.Range(0, before.Count).Where(i => !FieldEquals(before[i].Value, after[i].Value)).ToList();
        if (changed.Count == 0)
        {
            // Nothing changes: no event, no audit row, and the answer is the trigger as it is.
            var current = await TriggerStore.LastRunsAsync(connection, raw, [trigger.Id], cancellationToken).ConfigureAwait(false);
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(trigger.ToWire(now, current.GetValueOrDefault(trigger.Id)));
        }

        // AC-7: a widened or re-enabled event trigger never fires for events that happened before this change.
        var rearmed = !trigger.IsCron && (eventsChanged || (enabled && !trigger.Enabled));
        updated = updated with { UpdatedAt = now, ArmedAt = rearmed ? now : trigger.ArmedAt };
        await TriggerStore.UpdateAsync(connection, raw, updated, cancellationToken).ConfigureAwait(false);
        if (updated.IsCron)
        {
            await TriggerSchedules.UpsertAsync(scheduler, connection, raw, updated, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, FunctionTriggerChanged.Updated, tenant.OrganizationId, projectId, null,
            updated.Changed([.. changed.Select(i => before[i].Name)]), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionTriggerChanged.UpdatedType, "function_trigger", updated.Id.ToString(),
            AuditDiff.Of([.. changed.Select(i => before[i])], [.. changed.Select(i => after[i])]), tenant.OrganizationId, projectId, now), cancellationToken)
            .ConfigureAwait(false);
        var lastRuns = await TriggerStore.LastRunsAsync(connection, raw, [updated.Id], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(updated.ToWire(now, lastRuns.GetValueOrDefault(updated.Id)));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "trigger")] TriggerId triggerId,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IScheduler scheduler,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var trigger = await TriggerStore.FindAsync(connection, raw, function.Id, triggerId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (trigger is null)
        {
            return NotFound(function.Name, triggerId);
        }

        await TriggerStore.DeleteAsync(connection, raw, trigger.Id, cancellationToken).ConfigureAwait(false);
        if (trigger.IsCron)
        {
            await TriggerSchedules.DeleteAsync(scheduler, connection, raw, [trigger.Id], cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, FunctionTriggerChanged.Deleted, tenant.OrganizationId, projectId, null,
            (trigger with { Enabled = false }).Changed([]), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionTriggerChanged.DeletedType, "function_trigger", trigger.Id.ToString(),
            AuditDiff.Of(trigger.Fields(), null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    private static ProblemResult NotFound(string function, TriggerId triggerId) =>
        FunctionsErrors.TriggerNotFound.Problem($"The function '{function}' has no trigger {triggerId}.");

    private static void NotAllowed(List<FieldError> errors, bool given, string field, string holder)
    {
        if (given)
        {
            errors.Add(new FieldError("body", field, "not_allowed", $"{field} is not a field of {holder}."));
        }
    }

    private static void Required(List<FieldError> errors, bool missing, string field)
    {
        if (missing)
        {
            errors.Add(new FieldError("body", field, "required", $"{field} cannot be null; leave the field out to keep it."));
        }
    }

    private static bool SameList(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b, StringComparer.Ordinal);

    private static bool FieldEquals(object? a, object? b) =>
        a is IReadOnlyList<string> x && b is IReadOnlyList<string> y ? x.SequenceEqual(y, StringComparer.Ordinal) : Equals(a, b);
}
