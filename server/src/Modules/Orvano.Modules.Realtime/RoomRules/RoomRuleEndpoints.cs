using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Realtime.Persistence;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Realtime.RoomRules;

/// <summary>A room rule to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateRoomRuleRequest
{
    /// <summary>The rooms it covers: <c>*</c> for every room, or 1 to 8 room segments (letters, digits, <c>_</c> and <c>-</c>, at most 64 each) joined by dots, at most 128 characters. Matched by whole segments, case sensitively. It never changes.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Prefix { get; init; }

    /// <summary>Who may subscribe to <c>presence.{room}</c> and <c>broadcast.{room}</c>: at most 50 of <c>any</c>, <c>guests</c>, <c>users</c>, <c>owner</c> (the user whose ID is a segment of the room), <c>user:usr_…</c> and <c>label:&lt;label&gt;</c>. Left out: <c>["users"]</c>. Empty allows nobody.</summary>
    public IReadOnlyList<string?>? Join { get; init; }

    /// <summary>Who may track presence and broadcast, in the same grammar. Left out: <c>["users"]</c>. Empty allows nobody.</summary>
    public IReadOnlyList<string?>? Send { get; init; }
}

/// <summary>A change to a room rule. Its prefix never changes; a list left out stays.</summary>
internal sealed class UpdateRoomRuleRequest
{
    /// <summary>A new join list; empty allows nobody. Null is refused: leave the field out to keep it.</summary>
    public Optional<IReadOnlyList<string?>?> Join { get; init; }

    /// <summary>A new send list; empty allows nobody. Null is refused: leave the field out to keep it.</summary>
    public Optional<IReadOnlyList<string?>?> Send { get; init; }
}

/// <summary>A realtime room rule: who may join and who may send in the rooms under one prefix.</summary>
/// <param name="Prefix">The rooms it covers: <c>*</c>, or 1 to 8 room segments. The rule with the most matching segments wins, then <c>*</c>, then the default (signed in users).</param>
/// <param name="Join">Who may subscribe to the rooms' presence and broadcast channels, sorted.</param>
/// <param name="Send">Who may track presence and broadcast in them, sorted. A key or agent token also needs realtime.write.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its lists last changed.</param>
internal sealed record RoomRule(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static RoomRule From(RoomRuleRecord record) => new(record.Prefix, record.Join, record.Send, record.CreatedAt, record.UpdatedAt);
}

/// <summary>
/// The room rule endpoints (spec 0044, "API surface"): <c>/v1/realtime/room_rules</c>, <c>management</c>, in the
/// project the <c>Orvano-Project</c> header names. Every read and write runs in a <see cref="RealtimeDbContext"/>
/// transaction behind the project wall; every change writes its event and audit row in that transaction, and the
/// realtime dispatcher applies it at its place in the log.
/// </summary>
internal static class RoomRuleEndpoints
{
    /// <summary>The most room rules one project holds.</summary>
    public const int MaxPerProject = 100;

    private const string ListTool = """
        List the project's realtime room rules, ordered by prefix (* first), one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). A rule says who may join (subscribe to presence.{room} and broadcast.{room}) and who may send (track presence, broadcast) in the rooms under its prefix. The rule with the most matching segments wins, then *, then the default: signed in users may join and send.
        """;

    private const string CreateTool = """
        Create a realtime room rule. prefix: * or 1 to 8 room segments (letters, digits, _ and -) joined by dots, such as chat or doc.team1; it covers that room and every room under it. join and send: lists of any, guests, users, owner (the user whose usr_ ID is a segment of the room), user:usr_... and label:<label>; left out is ["users"], empty allows nobody. Needs the admin scope: without it the call answers agent.approval_required and a person must make the change.
        """;

    private const string UpdateTool = """
        Change a realtime room rule's join or send list by prefix (use * for the * rule). A list left out stays; empty allows nobody. Live subscriptions that lose the room are ended and members that lose send leave the room. Needs the admin scope, else agent.approval_required.
        """;

    private const string DeleteTool = """
        Delete a realtime room rule by prefix (use * for the * rule). Its rooms fall back to a shorter prefix's rule, the * rule or the default (signed in users). Needs the admin scope, else agent.approval_required.
        """;

    public static void Map(RouteGroupBuilder rules)
    {
        rules.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.RealtimeRead)
            .WithName("room_rule.list")
            .WithSummary("List the project's realtime room rules, ordered by prefix.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_room_rules", "List room rules", ListTool);

        rules.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.RealtimeWrite)
            .WithName("room_rule.create")
            .WithSummary("Create a room rule: who may join and who may send in the rooms under a prefix.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, RoomRuleErrors.Exists, RoomRuleErrors.LimitReached,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("create_room_rule", "Create a room rule", CreateTool, destructive: true);

        rules.MapGet("/{prefix}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.RealtimeRead)
            .WithName("room_rule.get")
            .WithSummary("Get one of the project's room rules by prefix.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, RoomRuleErrors.NotFound);

        rules.MapPatch("/{prefix}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.RealtimeWrite)
            .WithName("room_rule.update")
            .WithSummary("Change a room rule's join or send list. Its prefix never changes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, RoomRuleErrors.NotFound, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("update_room_rule", "Update a room rule", UpdateTool, destructive: true);

        rules.MapDelete("/{prefix}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.RealtimeWrite)
            .WithName("room_rule.delete")
            .WithSummary("Delete a room rule. Its rooms fall back to a shorter prefix, the * rule or the default.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, RoomRuleErrors.NotFound, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("delete_room_rule", "Delete a room rule", DeleteTool, destructive: true);
    }

    private static async Task<Ok<Page<RoomRule>>> ListAsync(PageRequest page, RealtimeDbContext db, CancellationToken cancellationToken)
    {
        string? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw PageRequest.InvalidCursor();
            }

            after = keys[0].GetString();
        }

        List<RoomRuleRecord> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await db.RoomRules
                .FromSql($"SELECT * FROM realtime.room_rules WHERE ({after}::text IS NULL OR prefix > {after}::text COLLATE \"C\") ORDER BY prefix COLLATE \"C\" LIMIT {page.Limit + 1}")
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(page.ToPage([.. rows.Select(RoomRule.From)], r => [r.Prefix]));
    }

    private static async Task<Results<Created<RoomRule>, ProblemResult>> CreateAsync(
        CreateRoomRuleRequest request,
        RealtimeDbContext db,
        ITenantContext tenant,
        HttpContext http,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (AgentRefusal(tenant, http) is { } refusal)
        {
            return refusal;
        }

        var errors = new List<FieldError>();
        if (!RoomName.IsPrefix(request.Prefix))
        {
            errors.Add(PrefixError("body", request.Prefix));
        }

        var join = Normalize("join", request.Join, errors) ?? ["users"];
        var send = Normalize("send", request.Send, errors) ?? ["users"];
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var rule = RoomRuleRecord.Create(projectId, request.Prefix, join, send, now);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = RoomRuleStore.Raw(db, transaction);
            if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
            }

            // Two creates in one project take turns before they count, so the cap holds.
            await RoomRuleStore.LockRulesAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            if (await db.RoomRules.AnyAsync(r => r.Prefix == rule.Prefix, cancellationToken).ConfigureAwait(false))
            {
                return Exists(rule.Prefix);
            }

            if (await db.RoomRules.CountAsync(cancellationToken).ConfigureAwait(false) >= MaxPerProject)
            {
                return RoomRuleErrors.LimitReached.Problem($"The project already holds {MaxPerProject} room rules, the most allowed.");
            }

            db.RoomRules.Add(rule);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Exists(rule.Prefix);
            }

            await outbox.WriteAsync(connection, raw, RoomRuleCreated.Definition, tenant.OrganizationId, projectId, null,
                new RoomRuleCreated(rule.Prefix, rule.Join, rule.Send), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(RoomRuleCreated.Type, "room_rule", rule.Prefix,
                AuditDiff.Of(null, rule.Fields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.Created($"/v1/realtime/room_rules/{rule.Prefix}", RoomRule.From(rule));
    }

    private static async Task<Results<Ok<RoomRule>, ProblemResult>> GetAsync(
        [FromRoute(Name = "prefix")] string prefix,
        RealtimeDbContext db,
        CancellationToken cancellationToken)
    {
        if (!RoomName.IsPrefix(prefix))
        {
            return PlatformErrors.ValidationFailed.Problem([PrefixError("path", prefix)]);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rule = await db.RoomRules.AsNoTracking().FirstOrDefaultAsync(r => r.Prefix == prefix, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rule is null ? NotFound(prefix) : TypedResults.Ok(RoomRule.From(rule));
    }

    private static async Task<Results<Ok<RoomRule>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "prefix")] string prefix,
        UpdateRoomRuleRequest request,
        RealtimeDbContext db,
        ITenantContext tenant,
        HttpContext http,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (AgentRefusal(tenant, http) is { } refusal)
        {
            return refusal;
        }

        var errors = new List<FieldError>();
        if (!RoomName.IsPrefix(prefix))
        {
            errors.Add(PrefixError("path", prefix));
        }

        string[]? join = null;
        if (request.Join.HasValue)
        {
            join = request.Join.Value is null
                ? Required("join", errors)
                : Normalize("join", request.Join.Value, errors);
        }

        string[]? send = null;
        if (request.Send.HasValue)
        {
            send = request.Send.Value is null
                ? Required("send", errors)
                : Normalize("send", request.Send.Value, errors);
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = RoomRuleStore.Raw(db, transaction);
        var rule = await FindForUpdateAsync(db, prefix, cancellationToken).ConfigureAwait(false);
        if (rule is null)
        {
            return NotFound(prefix);
        }

        var before = rule.Fields();
        if (!rule.Change(join, send, now))
        {
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(RoomRule.From(rule));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, raw, RoomRuleUpdated.Definition, tenant.OrganizationId, projectId, null,
            new RoomRuleUpdated(rule.Prefix, rule.Join, rule.Send), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(RoomRuleUpdated.Type, "room_rule", rule.Prefix,
            AuditDiff.Of(before, rule.Fields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(RoomRule.From(rule));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "prefix")] string prefix,
        RealtimeDbContext db,
        ITenantContext tenant,
        HttpContext http,
        IOutboxWriter outbox,
        IAuditWriter audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (AgentRefusal(tenant, http) is { } refusal)
        {
            return refusal;
        }

        if (!RoomName.IsPrefix(prefix))
        {
            return PlatformErrors.ValidationFailed.Problem([PrefixError("path", prefix)]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = RoomRuleStore.Raw(db, transaction);
        var rule = await FindForUpdateAsync(db, prefix, cancellationToken).ConfigureAwait(false);
        if (rule is null)
        {
            return NotFound(prefix);
        }

        db.RoomRules.Remove(rule);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, raw, RoomRuleDeleted.Definition, tenant.OrganizationId, projectId, null,
            new RoomRuleDeleted(rule.Prefix, rule.Join, rule.Send), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(RoomRuleDeleted.Type, "room_rule", rule.Prefix,
            AuditDiff.Of(rule.Fields(), null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    // Spec 0044, AC-9: an agent changes room rules only with admin, as with set_rules; checked before any read.
    private static ProblemResult? AgentRefusal(ITenantContext tenant, HttpContext http) =>
        tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true
            ? AccessErrors.AgentApprovalRequired.Problem("Room rules decide who may join and send in realtime rooms, and this agent token does not hold the admin scope. A person must make this change.")
            : null;

    // A list of principals, parsed, without repeats and in the stored order; null (with errors added) when bad.
    internal static string[]? Normalize(string field, IReadOnlyList<string?>? texts, List<FieldError> errors)
    {
        if (texts is null)
        {
            return null;
        }

        if (texts.Count > Principal.MaxPerList)
        {
            errors.Add(new FieldError("body", field, "too_many", $"A room rule's {field} list holds at most {Principal.MaxPerList} principals."));
            return null;
        }

        var principals = new List<Principal>(texts.Count);
        var valid = true;
        for (var i = 0; i < texts.Count; i++)
        {
            if (Principal.TryParse(texts[i], out var principal, out var error))
            {
                principals.Add(principal);
            }
            else
            {
                errors.Add(new FieldError("body", $"{field}[{i}]", "invalid_format", error));
                valid = false;
            }
        }

        return valid ? [.. principals.Distinct().Order().Select(p => p.ToString())] : null;
    }

    private static string[]? Required(string field, List<FieldError> errors)
    {
        errors.Add(new FieldError("body", field, "required", $"A room rule always has a {field} list; send [] to allow nobody, or leave the field out to keep it."));
        return null;
    }

    private static FieldError PrefixError(string place, string? prefix) => new(place, "prefix", "invalid_format",
        $"'{Shorten(prefix)}' is not a room prefix. Use * or 1 to 8 segments of letters, digits, _ and - (at most 64 each) joined by dots, at most 128 characters.");

    private static async Task<RoomRuleRecord?> FindForUpdateAsync(RealtimeDbContext db, string prefix, CancellationToken cancellationToken) =>
        await db.RoomRules.FromSql($"SELECT * FROM realtime.room_rules WHERE prefix = {prefix} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A room rule endpoint ran with no project in the tenant context.");

    private static ProblemResult NotFound(string prefix) =>
        RoomRuleErrors.NotFound.Problem($"The project has no room rule with the prefix '{Shorten(prefix)}'.");

    private static ProblemResult Exists(string prefix) =>
        RoomRuleErrors.Exists.Problem($"The project already has a room rule with the prefix '{prefix}'.");

    private static string Shorten(string? text) => text is null ? "" : text.Length <= 80 ? text : text[..80] + "...";
}
