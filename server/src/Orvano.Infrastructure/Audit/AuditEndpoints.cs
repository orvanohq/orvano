using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Wire.Api;
using Orvano.Wire.Audit;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Infrastructure.Audit;

/// <summary>
/// The audit log's read endpoints (spec 0014, "API surface"): the instance log on the <c>management</c> surface for admins
/// only, where the project is a filter; an agent token's own rows (spec 0033); and the agent activity of one project for
/// every member (spec 0080). Reading the log writes no audit row and no event.
/// </summary>
internal static class AuditEndpoints
{
    private static readonly IReadOnlyList<QueryParameter> Filters =
    [
        new(AuditFilters.ProjectIdName, "Only events of this project (prj_...), deleted or not.", WireSchemaRules.IdPattern(ProjectId.Prefix)),
        new(AuditFilters.ActorTypeName, "Only events made by this kind of caller.", Values: AuditActorTypeNames.All),
        new(AuditFilters.ActorIdName, "Only events made by this caller: an account, user, API key, agent or function ID.", WireSchemaRules.ActorIdPattern),
        new(AuditFilters.ActionName, "One action, such as api_key.created, or a family ending in .*, such as api_key.*.",
            @"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$|^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)?\.\*$"),
        new(AuditFilters.TargetTypeName, "Only events about this kind of thing, such as project or api_key.", "^[a-z][a-z0-9_]{0,62}$"),
        new(AuditFilters.TargetIdName, "Only events about this thing, by its ID or name. Needs target_type.", MaxLength: AuditFilters.MaxTargetIdLength),
        new(AuditFilters.OccurredFromName, "Only events at or after this time (RFC 3339 with an offset).", Format: "date-time"),
        new(AuditFilters.OccurredUntilName, "Only events before this time (RFC 3339 with an offset). Must be after occurred_from.", Format: "date-time"),
        new(AuditFilters.RequestIdName, "Only events made by this request (req_...).", WireSchemaRules.IdPattern(RequestId.Prefix)),
    ];

    private static readonly IReadOnlyList<QueryParameter> AgentActivityParameters =
    [
        new(AgentActivityFilters.AgentTokenIdName, "Only changes this agent token made (agt_...). A token of another project gives an empty page.",
            WireSchemaRules.IdPattern(AgentTokenId.Prefix)),
        new(AgentActivityFilters.ViaName, "mcp: only changes made through a tool call on /mcp; api: only changes made straight to the API.",
            Values: AgentActivityVia.All),
        new(AuditFilters.OccurredFromName, "Only changes at or after this time (RFC 3339 with an offset).", Format: "date-time"),
        new(AuditFilters.OccurredUntilName, "Only changes before this time (RFC 3339 with an offset). Must be after occurred_from.", Format: "date-time"),
    ];

    public static void Map(RouteGroupBuilder v1)
    {
        var events = v1.MapGroup("/audit_events").WithSurface(ApiSurface.Management);

        events.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Admin)
            .WithQueryParameters<AuditFilters, RouteHandlerBuilder>(Filters)
            .WithName("audit_events.list")
            .WithSummary("List the instance's audit events, newest first, narrowed by project, actor, action, target, time or request.")
            .WithErrors(AuditErrors.QueryTimeout);

        events.MapGet("/{audit_event_id}", GetAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("audit_events.get")
            .WithSummary("Get one audit event with every field and its diff.")
            .WithErrors(AuditErrors.NotFound, AuditErrors.QueryTimeout);

        v1.MapGet("/agent_activity", ListAgentActivityAsync)
            .WithSurface(ApiSurface.Management)
            .RequiresRole(ApiRole.Viewer)
            .RequiresProject()
            .WithQueryParameters<AgentActivityFilters, RouteHandlerBuilder>(AgentActivityParameters)
            .WithName("agent_activity.list")
            .WithSummary("List the changes agents made in the project, newest first, with the MCP tool that made each one. Viewers get no diff.")
            .WithErrors(AuditErrors.QueryTimeout);
    }

    /// <summary>
    /// <c>GET /v1/agent_activity</c> (spec 0080, AC-5): the project's agent rows for every member. The diff goes only to a
    /// developer or an admin, and the answer never carries the IP address or the organization.
    /// </summary>
    private static async Task<Ok<Page<AgentActivity>>> ListAgentActivityAsync(
        PageRequest page,
        AgentActivityFilters filters,
        Orvano.Contracts.ITenantContext tenant,
        HttpContext context,
        AuditQuery query,
        CancellationToken cancellationToken)
    {
        var project = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var showDiff = context.CallerRoleOf() is ApiRole.Developer or ApiRole.Admin;
        var rows = await query.ListAsync(AuditFilters.ForAgentActivity(project, filters), After(page), page.Limit, cancellationToken).ConfigureAwait(false);
        var items = rows.ConvertAll(e => ToActivity(e, showDiff));
        return TypedResults.Ok(page.ToPage(items, e => [e.OccurredAt, e.Id.ToString()]));
    }

    private static AgentActivity ToActivity(AuditEvent row, bool showDiff)
    {
        if (row.Actor is not { Type: AuditActorType.Agent, Id: { } id } || !AgentTokenId.TryParse(id, null, out var token))
        {
            throw new InvalidOperationException("An agent activity row has no agent token ID.");
        }

        return new AgentActivity(
            row.Id,
            row.OccurredAt,
            new AgentActivityAgent(token, row.Actor.Name),
            row.McpTool,
            row.Action,
            row.Target,
            showDiff ? row.Diff : null,
            row.RequestId);
    }

    /// <summary>
    /// <c>GET /v1/agent_token/audit_events</c> (spec 0033, AC-17): the calling agent token's own events in its own project,
    /// tagged <c>server</c>. It lives here because only this folder reads the audit table.
    /// </summary>
    public static void MapAgent(RouteGroupBuilder v1)
    {
        v1.MapGet("/agent_token/audit_events", ListAgentAsync)
            .WithSurface(ApiSurface.Server)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("agent_token.list_audit_events")
            .WithSummary("List the audit events the calling agent token made in its project, newest first. Never another caller's.")
            .WithErrors(AuditErrors.QueryTimeout);
    }

    private static async Task<Results<Ok<Page<AuditEvent>>, ProblemResult>> ListAgentAsync(
        PageRequest page, Orvano.Contracts.ITenantContext tenant, AuditQuery query, CancellationToken cancellationToken)
    {
        if (tenant.Actor is not { Type: Orvano.Wire.ActorType.Agent, Id: { } id } || tenant.ProjectId is not { } project)
        {
            return PlatformErrors.AuthForbidden.Problem("Only an agent token may call this.");
        }

        var after = After(page);
        var rows = await query.ListAsync(AuditFilters.ForAgent(AgentTokenId.From(id), project), after, page.Limit, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage(rows, e => [e.OccurredAt, e.Id.ToString()]));
    }

    private static (DateTimeOffset, Guid)? After(PageRequest page)
    {
        if (page.AfterKeys(2) is not { } keys)
        {
            return null;
        }

        if (keys[0].ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            || keys[1].ValueKind != JsonValueKind.String
            || !AuditEventId.TryParse(keys[1].GetString(), null, out var id))
        {
            throw PageRequest.InvalidCursor();
        }

        return (time, id.Value);
    }

    private static async Task<Ok<Page<AuditEvent>>> ListAsync(PageRequest page, AuditFilters filters, AuditQuery query, CancellationToken cancellationToken)
    {
        var rows = await query.ListAsync(filters, After(page), page.Limit, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage(rows, e => [e.OccurredAt, e.Id.ToString()]));
    }

    private static async Task<Results<Ok<AuditEvent>, ProblemResult>> GetAsync(
        [FromRoute(Name = "audit_event_id")] AuditEventId id,
        AuditQuery query,
        CancellationToken cancellationToken)
    {
        var found = await query.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return found is null
            ? AuditErrors.NotFound.Problem($"No audit event has the ID {id}.")
            : TypedResults.Ok(found);
    }
}
