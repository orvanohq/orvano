using System.Globalization;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Scheduling;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Triggers;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Functions;

/// <summary>
/// The one function delete (spec 0055, 0060, 0064; spec 0067, AC-12): <c>function.delete</c> and an approved
/// <c>function_delete</c> both run it on a function row they locked, in their open transaction, as the request's caller.
/// </summary>
internal sealed class FunctionDeletion(
    ITenantContext tenant,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    IDryRunContext dryRun,
    SourceFiles sources,
    BuildLogSignals<BuildId> signals,
    IScheduler scheduler,
    TimeProvider time)
{
    /// <summary>
    /// Locks the function's builds, deletes the function (its deployments, triggers and firings by the cascade, its cron
    /// schedules here), queues its images' removal and writes <c>function.deleted</c> with its audit row; with
    /// <paramref name="approvalId"/> the event and the diff name the approval. The caller commits, then calls
    /// <see cref="AfterCommit"/>.
    /// </summary>
    public async Task<IReadOnlyList<BuildId>> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionRow function,
        ApprovalId? approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(function);
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();

        // The builds are locked before they go, so a job's batch either lands first or finds its build gone.
        var builds = new List<(BuildId Id, bool Active)>();
        await using (var read = FunctionsSql.Command("SELECT id, status FROM functions.builds WHERE function_id = $1 ORDER BY id FOR UPDATE", connection, transaction,
            FunctionsSql.Uuid(function.Id.Value)))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                builds.Add((BuildId.From(reader.GetGuid(0)), BuildStatus.IsActive(reader.GetString(1))));
            }
        }

        long deployments;
        await using (var count = FunctionsSql.Command("SELECT count(*) FROM functions.deployments WHERE function_id = $1", connection, transaction,
            FunctionsSql.Uuid(function.Id.Value)))
        {
            deployments = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        // Spec 0064, AC-9, AC-17: the triggers and their firings go by the cascade, their schedules here.
        await TriggerSchedules.DeleteAsync(scheduler, connection, transaction,
            await TriggerStore.CronIdsAsync(connection, transaction, projectId, function.Id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        await using (var delete = FunctionsSql.Command("DELETE FROM functions.functions WHERE id = $1", connection, transaction, FunctionsSql.Uuid(function.Id.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (builds.Count > 0)
        {
            await queue.EnqueueAsync(connection, transaction, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [.. builds.Select(b => b.Id)]),
                new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + FunctionsJobs.ImageRemovalDelay },
                cancellationToken).ConfigureAwait(false);
        }

        var active = builds.Count(b => b.Active);
        await outbox.WriteAsync(connection, transaction, FunctionDeleted.Definition, tenant.OrganizationId, projectId, null,
            new FunctionDeleted(function.Id, function.Name, function.Runtime, builds.Count, active, function.Limits.TimeoutMs, function.Limits.MemoryMb,
                function.Limits.Concurrency, deployments, approvalId), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before =
            [.. function.Fields(), ("builds_deleted", (long)builds.Count), ("builds_active", (long)active), ("deployments_deleted", deployments)];
        if (approvalId is { } approval)
        {
            before = [.. before, ("approval_id", approval.ToString())];
        }

        await audit.WriteAsync(connection, transaction, new AuditEntry(FunctionDeleted.Type, "function", function.Id.ToString(),
            AuditDiff.Of(before, null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        if (dryRun.Active)
        {
            foreach (var build in builds)
            {
                dryRun.RecordFile(sources.PathOf(projectId, build.Id), "delete");
            }
        }

        return [.. builds.Select(b => b.Id)];
    }

    /// <summary>After the commit: removes the deleted builds' source files and wakes their log waiters; nothing in a dry run.</summary>
    public void AfterCommit(IReadOnlyList<BuildId> builds)
    {
        ArgumentNullException.ThrowIfNull(builds);
        if (dryRun.Active)
        {
            return;
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        foreach (var build in builds)
        {
            sources.Delete(projectId, build);
            signals.Pulse(build);
        }
    }

    /// <summary>A function's deployments, builds and triggers, in the open transaction.</summary>
    public static async Task<(long Deployments, long Builds, long Triggers)> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var count = FunctionsSql.Command("""
            SELECT (SELECT count(*) FROM functions.deployments WHERE function_id = $1),
                   (SELECT count(*) FROM functions.builds WHERE function_id = $1),
                   (SELECT count(*) FROM functions.triggers WHERE function_id = $1)
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value));
        await using var reader = await count.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>The digest of a function as a person is shown it (spec 0067, AC-11): its ID, name, active deployment and trigger count.</summary>
    public static byte[] Digest(FunctionRow function, long triggers)
    {
        ArgumentNullException.ThrowIfNull(function);
        return ApprovalDigests.OfDelete(ApprovalKinds.FunctionDelete, function.Id.ToString(), function.Name, function.ActiveDeployment?.Id.ToString(), triggers);
    }

    /// <summary>What an agent's function delete request hands the approval queue (spec 0067, AC-11).</summary>
    public static ApprovalRequest RequestFor(FunctionRow function, (long Deployments, long Builds, long Triggers) counts, string? reason, ApprovalAgent agent,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(function);
        List<string> warnings = [];
        if (function.ActiveDeployment is not null)
        {
            warnings.Add($"It is live: calls to /fn/{function.ProjectId}/{function.Name} will answer 404.");
        }

        if (counts.Triggers > 0)
        {
            warnings.Add("Its triggers stop firing.");
        }

        var lines = new[]
        {
            $"Delete function {function.Name} ({function.Id})",
            string.Create(CultureInfo.InvariantCulture,
                $"Its {Count(counts.Deployments, "deployment")}, {Count(counts.Builds, "build")}, {Count(counts.Triggers, "trigger")} and run history are removed for good."),
        };
        var preview = new ApprovalPreview(lines, Destructive: true, ChangesRules: false, [$"function {function.Name}"], warnings);
        return new ApprovalRequest(ApprovalKinds.FunctionDelete, function.Id.Value, function.Id.ToString(), $"Delete function {function.Name}", reason, preview,
            Digest(function, counts.Triggers), now + ApprovalLifetimes.Delete, agent);
    }

    private static string Count(long count, string noun) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {noun}{(count == 1 ? "" : "s")}");
}

/// <summary>
/// The <c>function_delete</c> kind of approval (spec 0067, AC-12, AC-13): the check reads the function on the app login
/// without locks (a gone function is runnable: its own delete event settles the approval); the run locks it by ID and
/// deletes it through <see cref="FunctionDeletion"/> as the approving person, when its parts still hash to the digest.
/// </summary>
internal sealed class FunctionDeleteApprovalTarget(NpgsqlDataSource database, FunctionsDbContext db, FunctionDeletion deletion) : IApprovalTarget
{
    public string Kind => ApprovalKinds.FunctionDelete;

    public string RequiredScope => ApiScopes.FunctionsWrite;

    public async Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var function = await FunctionStore.FindByIdAsync(connection, transaction, projectId, FunctionId.From(targetId), cancellationToken, lockClause: "")
            .ConfigureAwait(false);
        if (function is null)
        {
            return ApprovalTargetCheck.Runnable;
        }

        var counts = await FunctionDeletion.CountAsync(connection, transaction, function.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApprovalDigests.Matches(FunctionDeletion.Digest(function, counts.Triggers), digest) ? ApprovalTargetCheck.Runnable : Changed(function.Name);
    }

    public async Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var functionId = FunctionId.From(run.TargetId);
        IReadOnlyList<BuildId> builds;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            var function = await FunctionStore.FindByIdAsync(connection, raw, run.ProjectId, functionId, cancellationToken).ConfigureAwait(false);
            if (function is null)
            {
                // Its own delete event settles this approval (AC-13): a retry after this approval's own delete heals it.
                return ApprovalRunResult.Refused(FunctionsErrors.FunctionNotFound, $"The function {functionId} no longer exists.");
            }

            var counts = await FunctionDeletion.CountAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
            if (!ApprovalDigests.Matches(FunctionDeletion.Digest(function, counts.Triggers), run.Digest))
            {
                var changed = Changed(function.Name);
                return ApprovalRunResult.Void(changed.VoidReason!, changed.Detail!);
            }

            builds = await deletion.DeleteAsync(connection, raw, function, run.ApprovalId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        deletion.AfterCommit(builds);
        return ApprovalRunResult.Done;
    }

    private static ApprovalTargetCheck Changed(string name) =>
        new(ApprovalVoidReasons.TargetChanged, $"The function {name} went live, changed its active deployment or gained or lost a trigger since the delete was asked for.");
}
