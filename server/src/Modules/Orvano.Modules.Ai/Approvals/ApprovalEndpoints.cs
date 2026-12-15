using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>
/// <c>/v1/approvals</c> (spec 0061, "API surface"): the project's approvals, read by any member and by an agent for its
/// own; decided by a developer or admin only. Every read and write runs in an <see cref="AiDbContext"/> transaction, so
/// the project wall shows the project's own approvals only.
/// </summary>
internal static class ApprovalEndpoints
{
    private const string Pending = "pending";
    private const string Decided = "decided";
    private const string All = "all";

    private const string ListPendingApprovalsTool = """
        List the approvals this agent token asked for: changes (such as a migration that drops data) that wait for a person. Default status=pending; status=decided or all shows outcomes. Each has status pending, approved (the change ran), rejected (read note), voided (it can no longer run; plan again) or expired. Poll this after apply_migration answers pending_approval; do not apply the plan yourself again.
        """;

    public static void Map(RouteGroupBuilder approvals)
    {
        approvals.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("approval.list")
            .WithSummary("List the project's approvals: pending (the default, newest first), decided (newest decision first) or all. An agent sees only its own.")
            .McpTool("list_pending_approvals", "List pending approvals", ListPendingApprovalsTool);

        approvals.MapGet("/count", CountAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("approval.count_pending")
            .WithSummary("Count the project's pending approvals that have not expired, for the console's badge.");

        approvals.MapGet("/{approval_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("approval.get")
            .WithSummary("Get one approval in any state: what waits, who asked and why, and the decision. An agent sees only its own.")
            .WithErrors(ApprovalErrors.NotFound);

        approvals.MapPost("/{approval_id}/approve", ApproveAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("approval.approve")
            .WithSummary("Approve a pending approval: its change runs now, once, as you, after the agent's token, issuer and scope are checked again. A change that went stale or changed is voided and never runs.")
            .WithErrors(ApprovalErrors.NotFound, ApprovalErrors.Decided, ApprovalErrors.Expired, ApprovalErrors.Stale, ApprovalErrors.InProgress,
                ApprovalRunErrors.MigrationFailed, ApprovalRunErrors.ApplyInProgress, ApprovalRunErrors.BucketNotFound, ApprovalRunErrors.FunctionNotFound,
                ApprovalRunErrors.SiteNotFound, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed);

        approvals.MapPost("/{approval_id}/reject", RejectAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("approval.reject")
            .WithSummary("Reject a pending approval, with an optional note the agent can read. Nothing runs, and the plan stays planned.")
            .WithErrors(ApprovalErrors.NotFound, ApprovalErrors.Decided, ApprovalErrors.Expired, ApprovalErrors.InProgress, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<Page<ApprovalBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        AiDbContext db,
        ITenantContext tenant,
        IAccountDirectory accounts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        status ??= Pending;
        if (status is not (Pending or Decided or All))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "status", "invalid", "status is pending (the default), decided or all."));
        }

        var decided = status == Decided;
        var (afterTime, afterId) = CursorOf(page, decided);
        var agent = AgentOf(tenant);
        var now = time.GetUtcNow();
        List<Approval> rows;
        IReadOnlyDictionary<AgentTokenId, AgentToken> tokens;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var agentId = agent?.Value;
            rows = decided
                ? await db.Approvals.FromSql($"""
                    SELECT * FROM ai.approvals
                    WHERE (status <> 'pending' OR expires_at <= {now})
                      AND ({agentId}::uuid IS NULL OR agent_token_id = {agentId}::uuid)
                      AND ({afterTime}::timestamptz IS NULL OR (coalesce(decided_at, expires_at), id) < ({afterTime}::timestamptz, {afterId}::uuid))
                    ORDER BY coalesce(decided_at, expires_at) DESC, id DESC LIMIT {page.Limit + 1}
                    """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false)
                : await db.Approvals.FromSql($"""
                    SELECT * FROM ai.approvals
                    WHERE ({status == All} OR (status = 'pending' AND expires_at > {now}))
                      AND ({agentId}::uuid IS NULL OR agent_token_id = {agentId}::uuid)
                      AND ({afterId}::uuid IS NULL OR id < {afterId}::uuid)
                    ORDER BY id DESC LIMIT {page.Limit + 1}
                    """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            tokens = await TokensAsync(db, rows, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var bodies = await ApprovalBody.ManyAsync(rows, tokens, accounts, agent is not null, now, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage(bodies, b => decided
            ? [(b.DecidedAt ?? b.ExpiresAt).UtcDateTime.ToString("O", CultureInfo.InvariantCulture), b.Id.ToString()]
            : [b.Id.ToString()]));
    }

    private static async Task<Ok<ApprovalCountBody>> CountAsync(AiDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var count = await db.Approvals.CountAsync(a => a.Status == ApprovalStatuses.Pending && a.ExpiresAt > now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new ApprovalCountBody(count));
    }

    private static async Task<Results<Ok<ApprovalBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "approval_id")] ApprovalId approvalId,
        AiDbContext db,
        ITenantContext tenant,
        IAccountDirectory accounts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var agent = AgentOf(tenant);
        Approval? approval;
        IReadOnlyDictionary<AgentTokenId, AgentToken> tokens;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            approval = await db.Approvals.AsNoTracking().FirstOrDefaultAsync(a => a.Id == approvalId, cancellationToken).ConfigureAwait(false);
            tokens = approval is null ? new Dictionary<AgentTokenId, AgentToken>() : await TokensAsync(db, [approval], cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (approval is null || (agent is { } own && approval.AgentTokenId != own))
        {
            return NotFound(approvalId);
        }

        var bodies = await ApprovalBody.ManyAsync([approval], tokens, accounts, agent is not null, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(bodies[0]);
    }

    private static Task<Results<Ok<ApprovalBody>, ProblemResult>> ApproveAsync(
        [FromRoute(Name = "approval_id")] ApprovalId approvalId,
        DecideApprovalRequest request,
        ApprovalDecisions decisions,
        CancellationToken cancellationToken) =>
        decisions.DecideAsync(approvalId, approve: true, request.Note, cancellationToken);

    private static Task<Results<Ok<ApprovalBody>, ProblemResult>> RejectAsync(
        [FromRoute(Name = "approval_id")] ApprovalId approvalId,
        DecideApprovalRequest request,
        ApprovalDecisions decisions,
        CancellationToken cancellationToken) =>
        decisions.DecideAsync(approvalId, approve: false, request.Note, cancellationToken);

    /// <summary>The agent tokens still on record for a page of approvals, read in the caller's transaction.</summary>
    internal static async Task<IReadOnlyDictionary<AgentTokenId, AgentToken>> TokensAsync(AiDbContext db, IReadOnlyCollection<Approval> approvals, CancellationToken cancellationToken)
    {
        var ids = approvals.Select(a => a.AgentTokenId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<AgentTokenId, AgentToken>();
        }

        var tokens = await db.AgentTokens.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return tokens.ToDictionary(t => t.Id);
    }

    /// <summary>The calling agent's token, or <see langword="null"/> for a person.</summary>
    private static AgentTokenId? AgentOf(ITenantContext tenant) =>
        tenant.Actor is { Type: ActorType.Agent, Id: { } id } ? AgentTokenId.From(id) : null;

    private static (DateTimeOffset? Time, Guid? Id) CursorOf(PageRequest page, bool decided)
    {
        if (page.AfterKeys(decided ? 2 : 1) is not { } keys)
        {
            return (null, null);
        }

        var idKey = keys[decided ? 1 : 0];
        if (idKey.ValueKind != JsonValueKind.String || !ApprovalId.TryParse(idKey.GetString(), null, out var id))
        {
            throw PageRequest.InvalidCursor();
        }

        if (!decided)
        {
            return (null, id.Value);
        }

        return keys[0].ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? (at, id.Value)
            : throw PageRequest.InvalidCursor();
    }

    internal static ProblemResult NotFound(ApprovalId approvalId) =>
        ApprovalErrors.NotFound.Problem($"The project has no approval with the ID {approvalId} that you may see.");
}

/// <summary>The run errors an approve passes on from the target (spec 0061, AC-11), declared here for the contract.</summary>
internal static class ApprovalRunErrors
{
    /// <summary>The Database module's <c>db.migration_failed</c>, as the contract names it.</summary>
    public static readonly ErrorDefinition MigrationFailed = new("db.migration_failed", 422, "The migration failed",
        "A statement of the migration failed, so it rolled back and nothing changed. The approval stays pending.",
        "Fix the data the statement tripped on, or ask the agent to plan again.", "/docs/start/approvals/");

    /// <summary>The Database module's <c>db.apply_in_progress</c>, as the contract names it.</summary>
    public static readonly ErrorDefinition ApplyInProgress = new("db.apply_in_progress", 409, "Another change holds the schema",
        "Another migration or a project delete holds the project's schema. The approval stays pending.",
        "Wait for the Retry-After seconds, then approve again.", "/docs/start/approvals/");

    /// <summary>The Storage module's <c>storage.bucket_not_found</c>, as the contract names it: a bucket delete's target is gone (spec 0067).</summary>
    public static readonly ErrorDefinition BucketNotFound = new("storage.bucket_not_found", 404, "Bucket not found",
        "The project has no bucket with this name, or its rules let you do nothing with its files. A bucket with no rules is open only to server keys, project members and agents with admin.",
        "List the project's buckets. A bucket name is lowercase letters, digits, _ and -.",
        "/docs/storage/buckets-files/");

    /// <summary>The Functions module's <c>function.not_found</c>, as the contract names it: a function delete's target is gone (spec 0067).</summary>
    public static readonly ErrorDefinition FunctionNotFound = new("function.not_found", 404, "Function not found",
        "The project has no function with this name, or, on a call, the function's invoke rule does not let this caller call it (spec 0062): the two answer alike.",
        "List the project's functions. A function name is lowercase letters, digits and hyphens. To call a function, open its invoke rule or call with a server key holding functions.write.",
        "/docs/functions/runtimes-and-builds/");

    /// <summary>The Sites module's <c>site.not_found</c>, as the contract names it: a site delete's target is gone (spec 0090).</summary>
    public static readonly ErrorDefinition SiteNotFound = new("site.not_found", 404, "Site not found",
        "The project has no site with this name.",
        "List the project's sites. A site name is lowercase letters, digits and single hyphens.",
        "/docs/sites/static-sites/");
}
