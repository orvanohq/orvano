using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>
/// The queue behind <see cref="IApprovalRequests"/> (spec 0061, "Request"): in one Ai transaction under the project's
/// approval lock, answers the agent's pending approval of the same target when there is one (nothing written, the
/// request's <c>Idempotency-Key</c> marked committed), else checks the limit and inserts a pending approval with
/// <c>approval.requested</c> and its audit row (actor the agent). A dry run rolls it all back.
/// </summary>
internal sealed partial class ApprovalRequests(
    AiDbContext db,
    ITenantContext tenant,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IdempotencyClaim idempotency,
    IDryRunContext dryRun,
    IOptions<AiOptions> options,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<ApprovalRequests> logger) : IApprovalRequests
{
    public async Task<ApprovalTicket> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("An approval was asked for with no project in the tenant context.");
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("An approval was asked for with no organization in the tenant context.");
        if (request.Title.Length is < 1 or > 300)
        {
            throw new ArgumentException("An approval title is 1 to 300 characters.", nameof(request));
        }

        var agent = request.Agent;
        var now = time.GetUtcNow();
        var limit = options.Value.Approvals.MaxPendingPerProject;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Requests in one project take turns, so the limit and the one pending approval per target and token hold.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({"ai.approvals:" + projectId.Value}))", cancellationToken).ConfigureAwait(false);
        var existing = await db.Approvals.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Status == ApprovalStatuses.Pending && a.Kind == request.Kind && a.TargetId == request.TargetId && a.AgentTokenId == agent.TokenId,
                cancellationToken).ConfigureAwait(false);
        var (connection, raw) = AgentTokenEndpoints.Raw(db, transaction);
        if (existing is not null)
        {
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new ApprovalTicket(existing.Id, existing.StatusAt(now), existing.ExpiresAt, Created: false);
        }

        if (await db.Approvals.CountAsync(a => a.Status == ApprovalStatuses.Pending && a.ExpiresAt > now, cancellationToken).ConfigureAwait(false) >= limit)
        {
            throw new ApiException(ApprovalErrors.LimitReached, $"The project already holds {limit} pending approvals, the most this instance allows.",
                $"Approve or reject the pending ones first. A project holds at most {limit} pending approvals.");
        }

        var expiresAt = request.TargetExpiresAt < agent.ExpiresAt ? request.TargetExpiresAt : agent.ExpiresAt;
        var approval = Approval.Request(projectId, organizationId, request.Kind, request.TargetId, request.TargetDisplayId, agent.TokenId, agent.Name,
            agent.IssuedBy, agent.Via, request.Title, request.Reason, ApprovalPreviewBody.From(request.Preview).ToJson(), request.Digest, expiresAt, now);
        db.Approvals.Add(approval);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await ApprovalWrites.RequestedAsync(outbox, audit, connection, raw, approval, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();

        if (!dryRun.Active)
        {
            metrics.ApprovalRequested(approval.Kind);
            LogRequested(logger, approval.Id, approval.Kind, request.TargetDisplayId, agent.TokenId, projectId);
        }

        return new ApprovalTicket(approval.Id, ApprovalStatuses.Pending, approval.ExpiresAt, Created: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The agent {AgentTokenId} asked for approval {ApprovalId} of the {Kind} {TargetId} in the project {ProjectId}")]
    private static partial void LogRequested(ILogger logger, ApprovalId approvalId, string kind, string targetId, AgentTokenId agentTokenId, ProjectId projectId);
}
