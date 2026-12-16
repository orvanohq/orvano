using System.Globalization;
using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

/// <summary>What an agent's waiting migration apply hands the approval queue (spec 0061, AC-3): built from the stored plan only.</summary>
internal static class MigrationApprovals
{
    public const string Kind = "migration";

    public static ApprovalRequest RequestFor(MigrationRecord record, string? reason, ApprovalAgent agent)
    {
        ArgumentNullException.ThrowIfNull(record);
        var operations = MigrationBody.OperationsOf(record.OperationsJson);
        var rulesTables = operations.Where(o => o.Type == OperationTypes.SetRules && o.Table is not null).Select(o => o.Table!).Distinct(StringComparer.Ordinal).ToList();
        var destructive = record.Confirm.Count > 0;
        var preview = new ApprovalPreview(
            record.Statements,
            destructive,
            rulesTables.Count > 0,
            destructive ? record.Confirm : rulesTables,
            [.. MigrationBody.WarningsOf(record.WarningsJson).Select(w => w.Message)]);
        return new ApprovalRequest(Kind, record.Id.Value, record.Id.ToString(), MigrationTitles.Of(operations), reason, preview,
            MigrationDigest.Of(record), record.ExpiresAt, agent);
    }
}

/// <summary>
/// The <c>migration</c> kind of approval (spec 0061): the check reads the plan and the schema version without locks; the
/// run applies the plan through <see cref="MigrationApplier"/> as the request's caller (the approving person), with the
/// digest checked under the apply's own locks.
/// </summary>
internal sealed class MigrationApprovalTarget(NpgsqlDataSource database, MigrationApplier applier, IFileReferences files, TimeProvider time) : IApprovalTarget
{
    public string Kind => MigrationApprovals.Kind;

    public string RequiredScope => ApiScopes.DatabaseWrite;

    public async Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken)
    {
        var migrationId = MigrationId.From(targetId);
        MigrationRecord? record;
        StoredSchema schema;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            record = await MigrationStore.GetAsync(connection, transaction, projectId, migrationId, forUpdate: false, cancellationToken).ConfigureAwait(false);
            schema = record is null
                ? StoredSchema.Empty
                : await SchemaStore.ReadAsync(connection, transaction, projectId, record.DatabaseId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        return record switch
        {
            null => new ApprovalTargetCheck(ApprovalVoidReasons.PlanMissing, $"The migration {migrationId} was discarded or trimmed."),
            // Applied by this approval's own approve, whose Ai commit did not land: heal it, never void it.
            { Status: MigrationBody.Applied, ApprovalId: { } ranFor, AppliedAt: { } ranAt } when ranFor == approvalId.Value =>
                ApprovalTargetCheck.RanUnder(record.AppliedBy is { Type: "account", Id: { } person } ? AccountId.From(person) : null, ranAt),
            { Status: MigrationBody.Applied } => new ApprovalTargetCheck(ApprovalVoidReasons.PlanApplied, $"The migration {migrationId} was already applied."),
            { } expired when expired.ExpiresAt <= now => new ApprovalTargetCheck(ApprovalVoidReasons.PlanExpired, $"The plan {migrationId} expired."),
            { } changed when !MigrationDigest.Matches(changed, digest) =>
                new ApprovalTargetCheck(ApprovalVoidReasons.PlanChanged, $"The migration {migrationId} is no longer the plan that was asked for."),
            { } stale when stale.BaseVersion != schema.Version => new ApprovalTargetCheck(ApprovalVoidReasons.PlanStale,
                string.Create(CultureInfo.InvariantCulture, $"The migration {migrationId} was planned on schema version {stale.BaseVersion}, and the schema is at version {schema.Version} now.")),
            _ => ApprovalTargetCheck.Runnable,
        };
    }

    public async Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var migrationId = MigrationId.From(run.TargetId);
        MigrationRecord? record;
        string? databaseName = null;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, run.ProjectId, cancellationToken).ConfigureAwait(false);
            record = await MigrationStore.GetAsync(connection, transaction, run.ProjectId, migrationId, forUpdate: false, cancellationToken).ConfigureAwait(false);
            if (record is not null)
            {
                databaseName = await DatabaseDirectory.NameOfAsync(connection, transaction, run.ProjectId, record.DatabaseId, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (record is { Status: MigrationBody.Applied, ApprovalId: { } ranFor } && ranFor == run.ApprovalId.Value)
        {
            // It already ran under this approval (the approve's own commit was lost): never run it again.
            return ApprovalRunResult.Done;
        }

        // Spec 0094, AC-14: the migration row names its database; a migration gone with its database is a missing plan.
        if (record is null || databaseName is null)
        {
            return ApprovalRunResult.Void(ApprovalVoidReasons.PlanMissing, $"The migration {migrationId} was discarded or trimmed, or its database was deleted.");
        }

        // The applier reads the plan again under its locks; this read only names the buckets to ask Storage about first.
        var buckets = await MigrationEndpoints.FindBucketsAsync(files, run.ProjectId, MigrationBody.OperationsOf(record.OperationsJson), cancellationToken).ConfigureAwait(false);
        var target = new TargetDatabase(run.ProjectId, record.DatabaseId, databaseName);
        var outcome = await applier.ApplyAsync(target, run.OrganizationId, migrationId, buckets, new ApprovalBinding(run.ApprovalId, run.Digest), cancellationToken)
            .ConfigureAwait(false);
        if (outcome.Applied is not null)
        {
            return ApprovalRunResult.Done;
        }

        var refusal = outcome.Refusal ?? throw new InvalidOperationException("An apply answered neither a migration nor a refusal.");
        if (outcome.VoidReason is { } reason)
        {
            return ApprovalRunResult.Void(reason, refusal.Detail);
        }

        int? retryAfter = refusal.Headers?.TryGetValue(ApiHeaders.RetryAfter, out var seconds) == true
            && int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return ApprovalRunResult.Refused(refusal.Definition, refusal.Detail, retryAfter);
    }
}
