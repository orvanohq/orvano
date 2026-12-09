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
/// The audit log's two read endpoints (spec 0014, "API surface"), on the <c>management</c> surface and for admins only.
/// Neither acts in a project: the project is a filter. Reading the log writes no audit row and no event.
/// </summary>
internal static class AuditEndpoints
{
    private static readonly IReadOnlyList<QueryParameter> Filters =
    [
        new(AuditFilters.ProjectIdName, "Only events of this project (prj_...), deleted or not.", WireSchemaRules.IdPattern(ProjectId.Prefix)),
        new(AuditFilters.ActorTypeName, "Only events made by this kind of caller.", Values: AuditActorTypeNames.All),
        new(AuditFilters.ActorIdName, "Only events made by this caller: an account, user, API key or agent ID.", WireSchemaRules.ActorIdPattern),
        new(AuditFilters.ActionName, "One action, such as api_key.created, or a family ending in .*, such as api_key.*.",
            @"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$|^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)?\.\*$"),
        new(AuditFilters.TargetTypeName, "Only events about this kind of thing, such as project or api_key.", "^[a-z][a-z0-9_]{0,62}$"),
        new(AuditFilters.TargetIdName, "Only events about this thing, by its ID or name. Needs target_type.", MaxLength: AuditFilters.MaxTargetIdLength),
        new(AuditFilters.OccurredFromName, "Only events at or after this time (RFC 3339 with an offset).", Format: "date-time"),
        new(AuditFilters.OccurredUntilName, "Only events before this time (RFC 3339 with an offset). Must be after occurred_from.", Format: "date-time"),
        new(AuditFilters.RequestIdName, "Only events made by this request (req_...).", WireSchemaRules.IdPattern(RequestId.Prefix)),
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
