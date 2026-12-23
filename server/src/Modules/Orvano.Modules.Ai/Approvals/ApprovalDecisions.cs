using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>
/// A person's approve or reject (spec 0061, "Approve" and "Reject"). One Ai transaction locks the approval row without
/// waiting; a pending, live approval is then checked (the agent's cap, then for approve the target's own run under its
/// locks) and its decision written with its event and audit row. The run happens while the row lock is held, so two
/// decisions never both act; a run that fails without the plan being at fault rolls the Ai transaction back and the
/// approval stays pending.
/// </summary>
internal sealed partial class ApprovalDecisions(
    AiDbContext db,
    ITenantContext tenant,
    IEnumerable<IApprovalTarget> targets,
    AgentCap cap,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IAccountDirectory accounts,
    IDryRunContext dryRun,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<ApprovalDecisions> logger)
{
    private const string RetryAfterSeconds = "5";

    public async Task<Results<Ok<ApprovalBody>, ProblemResult>> DecideAsync(ApprovalId approvalId, bool approve, string? note, CancellationToken cancellationToken)
    {
        var (checkedNote, noteError) = ApprovalText.Check(note, "note");
        if (noteError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "note", "invalid", noteError));
        }

        if (tenant.Actor is not { Type: ActorType.Account, Id: { } accountId })
        {
            return PlatformErrors.AuthForbidden.Problem("Only a person may decide an approval.");
        }

        var person = AccountId.From(accountId);
        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("An approval decision ran with no project in the tenant context.");
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("An approval decision ran with no organization in the tenant context.");
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Approval? approval;
        try
        {
            var rows = await db.Approvals.FromSql($"SELECT * FROM ai.approvals WHERE id = {approvalId.Value} FOR NO KEY UPDATE NOWAIT")
                .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            approval = rows.Count == 0 ? null : rows[0];
        }
        catch (Exception exception) when (IsLockNotAvailable(exception))
        {
            return ApprovalErrors.InProgress.Problem($"Another request is deciding the approval {approvalId} right now.")
                .WithHeader(ApiHeaders.RetryAfter, RetryAfterSeconds);
        }

        if (approval is null)
        {
            return ApprovalEndpoints.NotFound(approvalId);
        }

        if (!approval.IsPending)
        {
            return ApprovalErrors.Decided.Problem(await DecidedDetailAsync(approval, cancellationToken).ConfigureAwait(false));
        }

        if (!approval.IsLive(now))
        {
            return ApprovalErrors.Expired.Problem(string.Create(CultureInfo.InvariantCulture,
                $"The approval {approvalId} expired at {approval.ExpiresAt.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}, when its plan or its agent token did."));
        }

        var (connection, raw) = AgentTokenEndpoints.Raw(db, transaction);
        if (!approve)
        {
            approval.Reject(person, checkedNote, now);
            return await FinishAsync(connection, raw, transaction, approval, null, cancellationToken).ConfigureAwait(false);
        }

        var target = targets.SingleOrDefault(t => t.Kind == approval.Kind)
            ?? throw new InvalidOperationException($"No approval target handles the kind '{approval.Kind}'.");
        var capped = await cap.CheckAsync(connection, raw, approval, target.RequiredScope, now, hold: true, cancellationToken).ConfigureAwait(false);
        if (capped.VoidReason is { } capReason)
        {
            approval.Void(person, capReason, now);
            return await FinishAsync(connection, raw, transaction, approval, capped.Detail, cancellationToken).ConfigureAwait(false);
        }

        // The target runs in its own transaction as this request's caller, while this one holds the approval's row.
        var ran = await target.RunAsync(new ApprovalRun(projectId, organizationId, approval.TargetId, approval.Digest, approval.Id), cancellationToken)
            .ConfigureAwait(false);
        if (ran.Ran)
        {
            approval.Approve(person, checkedNote, now);
            return await FinishAsync(connection, raw, transaction, approval, null, cancellationToken).ConfigureAwait(false);
        }

        if (ran.VoidReason is { } runReason)
        {
            approval.Void(person, runReason, now);
            return await FinishAsync(connection, raw, transaction, approval, ran.Detail, cancellationToken).ConfigureAwait(false);
        }

        // Not the plan's fault (the schema busy, the project gone): nothing is written and the approval stays pending.
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        var refused = ran.Error ?? throw new InvalidOperationException("An approval run answered neither ran, void nor refused.");
        var headers = ran.RetryAfterSeconds is { } seconds
            ? new Dictionary<string, string> { [ApiHeaders.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture) }
            : null;
        throw new ApiException(refused, ran.Detail ?? refused.Title, headers: headers);
    }

    private async Task<Results<Ok<ApprovalBody>, ProblemResult>> FinishAsync(
        NpgsqlConnection connection, NpgsqlTransaction raw, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, Approval approval,
        string? voidDetail, CancellationToken cancellationToken)
    {
        if (!await ApprovalWrites.DecidedAsync(outbox, audit, connection, raw, approval, cancellationToken).ConfigureAwait(false))
        {
            // The row lock makes this unreachable; answer as a decided approval rather than write anything.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return ApprovalErrors.Decided.Problem($"The approval {approval.Id} is no longer pending.");
        }

        var tokens = await ApprovalEndpoints.TokensAsync(db, [approval], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            if (approval.Status == ApprovalStatuses.Voided)
            {
                metrics.ApprovalVoided(approval.Kind, approval.VoidReason!);
            }
            else
            {
                metrics.ApprovalDecided(approval.Kind, approval.Status);
            }

            LogDecided(logger, approval.Id, approval.Kind, approval.TargetDisplayId, approval.Status, approval.VoidReason ?? "none");
        }

        if (approval.Status == ApprovalStatuses.Voided)
        {
            return ApprovalErrors.Stale.Problem($"The approval {approval.Id} was voided ({approval.VoidReason}) and nothing ran: {voidDetail}");
        }

        var bodies = await ApprovalBody.ManyAsync([approval], tokens, accounts, forAgent: false, approval.DecidedAt!.Value, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(bodies[0]);
    }

    /// <summary>The <c>NOWAIT</c> refusal, which EF Core's execution strategy may wrap.</summary>
    private static bool IsLockNotAvailable(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string> DecidedDetailAsync(Approval approval, CancellationToken cancellationToken)
    {
        var name = approval.DecidedBy is { } by ? (await accounts.GetAsync(by, cancellationToken).ConfigureAwait(false))?.Name : null;
        var who = approval.DecidedBy is null ? "Orvano" : name ?? "a former member";
        return approval.Status == ApprovalStatuses.Voided
            ? $"The approval {approval.Id} was voided ({approval.VoidReason}) by {who}."
            : $"The approval {approval.Id} was {approval.Status} by {who}.";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Approval {ApprovalId} of the {Kind} {TargetId}: {Decision} ({VoidReason})")]
    private static partial void LogDecided(ILogger logger, ApprovalId approvalId, string kind, string targetId, string decision, string voidReason);
}
