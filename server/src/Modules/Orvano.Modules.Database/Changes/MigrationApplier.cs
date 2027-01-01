using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

/// <summary>What an approval binds an apply to (spec 0061): the approval, and the digest of the plan a person saw.</summary>
internal sealed record ApprovalBinding(ApprovalId Id, byte[] Digest);

/// <summary>
/// The answer of <see cref="MigrationApplier.ApplyAsync"/> (spec 0061): exactly one of <see cref="Applied"/>, or a
/// <see cref="Refusal"/>. A refusal that means the plan can never run as recorded carries the <see cref="VoidReason"/> an
/// approval is voided with; one without (the project gone, the schema busy) may pass on a later try.
/// </summary>
internal sealed record ApplyOutcome(MigrationBody? Applied, ProblemResult? Refusal, string? VoidReason)
{
    public static ApplyOutcome Done(MigrationBody applied) => new(applied, null, null);

    public static ApplyOutcome Refused(ProblemResult refusal) => new(null, refusal, null);

    public static ApplyOutcome Void(ProblemResult refusal, string reason) => new(null, refusal, reason);
}

/// <summary>
/// Applies a planned migration (spec 0028, "Flows", Apply). The only code in the module that opens a bypass tenant
/// transaction (AC-16, pinned by an architecture test): the DDL runs as the project's <c>owner</c> role, the
/// <c>db_meta</c>, outbox and audit writes run as the app login through <c>RunAsPlatformAsync</c>, all in one
/// transaction, so a failure leaves nothing behind. The statements that run are the planner's on the locked schema,
/// never text read back from <c>db_meta</c>.
/// </summary>
internal sealed partial class MigrationApplier(
    ITenantDatabase tenants,
    ITenantContext tenant,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IDryRunContext dryRun,
    DatabaseMetrics metrics,
    IOptions<DatabaseModuleOptions> options,
    TimeProvider time,
    ILogger<MigrationApplier> logger)
{
    /// <summary>
    /// Runs the plan. Answers the applied migration, or the refusal: <c>project.not_found</c> or <c>db.apply_in_progress</c>
    /// (no void reason), or <c>db.migration_not_found</c> (<c>plan_missing</c>), <c>db.migration_not_planned</c>
    /// (<c>plan_applied</c>), <c>db.migration_expired</c> (<c>plan_expired</c>), <c>db.plan_stale</c> (<c>plan_stale</c>),
    /// <c>db.migration_invalid</c> (<c>plan_invalid</c>), or, for an approved run whose stored plan no longer hashes to
    /// <paramref name="approval"/>'s digest under the locks, <c>db.plan_stale</c> (<c>plan_changed</c>). A migration of
    /// another database answers <c>db.migration_not_found</c> (spec 0094, AC-13). A failing statement
    /// throws <see cref="ApiException"/> with <c>db.migration_failed</c> after the rollback. With an
    /// <paramref name="approval"/>, <c>migration.applied</c> names it.
    /// </summary>
    public async Task<ApplyOutcome> ApplyAsync(TargetDatabase database, OrganizationId organizationId, MigrationId migrationId,
        IReadOnlySet<string>? buckets, ApprovalBinding? approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        var projectId = database.Project;
        TenantTransaction transaction;
        try
        {
            transaction = await tenants.BeginAsync(projectId, database.Id, TenantAccess.Bypass, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ProjectNotProvisionedException)
        {
            return ApplyOutcome.Refused(ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists."));
        }

        await using (transaction)
        {
            var target = new PlanTarget(ProjectSchema.SchemaName(projectId, database.Id), ProjectSchema.ApiRole(projectId), buckets);
            var now = time.GetUtcNow();
            ProblemResult? refusal = null;
            StoredSchema? locked = null;
            MigrationRecord? record = null;
            try
            {
                await transaction.RunAsPlatformAsync(async (connection, platform) =>
                {
                    if (!await projects.HoldAsync(connection, platform, projectId, cancellationToken).ConfigureAwait(false))
                    {
                        refusal = ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
                        return;
                    }

                    locked = await SchemaStore.LockAsync(connection, platform, projectId, database.Id, now, cancellationToken).ConfigureAwait(false);
                    record = await MigrationStore.GetAsync(connection, platform, projectId, migrationId, forUpdate: true, cancellationToken).ConfigureAwait(false);
                    if (record is not null && record.DatabaseId != database.Id)
                    {
                        record = null;
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
            {
                return ApplyOutcome.Refused(DatabaseErrors.ApplyInProgress.Problem("Another migration, a database delete or a project delete holds this database's schema.")
                    .WithHeader("Retry-After", "5"));
            }

            if (refusal is not null)
            {
                return ApplyOutcome.Refused(refusal);
            }

            refusal = MigrationEndpoints.RefusalFor(record, migrationId, now);
            if (refusal is not null)
            {
                return ApplyOutcome.Void(refusal, VoidReasonOf(record, now));
            }

            // Spec 0061, AC-9: under the schema lock and the row lock, the stored plan must still be the one a person saw.
            if (approval is not null && !MigrationDigest.Matches(record!, approval.Digest))
            {
                Count("stale");
                return ApplyOutcome.Void(DatabaseErrors.PlanStale.Problem(
                    $"The migration {migrationId} is no longer the plan approval {approval.Id} was asked for, so it does not run."), ApprovalVoidReasons.PlanChanged);
            }

            if (locked!.Version != record!.BaseVersion)
            {
                Count("stale");
                return ApplyOutcome.Void(Stale(record.BaseVersion, locked.Version), ApprovalVoidReasons.PlanStale);
            }

            var operations = MigrationBody.OperationsOf(record.OperationsJson);
            var (plan, errors) = OperationValidator.Validate(record.Description, operations).Count == 0
                ? MigrationPlanner.Plan(locked.Document, operations, target)
                : (null, [new FieldError("body", "operations", "invalid", "The stored operations no longer pass the shape rules.")]);
            // Spec 0051, AC-2: a bucket deleted since the plan refuses the apply by name, not as a stale plan.
            if (errors.Count > 0 && errors.All(e => e.Code == "bucket_not_found"))
            {
                return ApplyOutcome.Void(DatabaseErrors.MigrationInvalid.Problem([.. errors]), ApprovalVoidReasons.PlanInvalid);
            }

            if (plan is null || errors.Count > 0 || !plan.Statements.SequenceEqual(record.Statements, StringComparer.Ordinal))
            {
                Count("stale");
                return ApplyOutcome.Void(DatabaseErrors.PlanStale.Problem(
                    $"The migration {migrationId} no longer plans to the same SQL on the current schema, so what was reviewed is not what would run."),
                    ApprovalVoidReasons.PlanStale);
            }

            var started = Stopwatch.GetTimestamp();
            await RunAsync(transaction, plan.Statements, migrationId, database, started, cancellationToken).ConfigureAwait(false);

            var version = locked.Version + 1;
            var actor = StoredActor.From(tenant.Actor);
            await transaction.RunAsPlatformAsync(async (connection, platform) =>
            {
                await SchemaStore.SaveAsync(connection, platform, projectId, database.Id, version, plan.Document, now, cancellationToken).ConfigureAwait(false);
                await MigrationStore.MarkAppliedAsync(connection, platform, projectId, migrationId, version, actor, now, approval?.Id.Value, cancellationToken).ConfigureAwait(false);
                await outbox.WriteAsync(connection, platform, MigrationApplied.Definition, organizationId, projectId, null,
                    new MigrationApplied(migrationId, version, record.Tables, database.Id, database.Name, approval?.Id), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, platform, new AuditEntry(MigrationApplied.Type, "migration", migrationId.ToString(),
                    AuditDiff.Of([("status", MigrationBody.Planned), ("version", record.BaseVersion)], [("status", MigrationBody.Applied), ("version", version), ("database", database.Name)]),
                    organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            var duration = Stopwatch.GetElapsedTime(started);
            if (!dryRun.Active)
            {
                Count("applied");
                metrics.Ran("applied", duration);
                LogApplied(logger, migrationId, projectId, version, plan.Statements.Count, duration.TotalMilliseconds);
            }

            var applied = record with { Status = MigrationBody.Applied, Version = version, AppliedBy = actor, AppliedAt = now, ApprovalId = approval?.Id.Value };
            return ApplyOutcome.Done(MigrationBody.From(applied, now, version));
        }
    }

    /// <summary>
    /// Runs each statement in order under <c>Database:Migrations:ApplyTimeout</c> for the whole loop, recording each in a
    /// dry run. A Postgres refusal, or the bound passing, rolls back and throws <c>db.migration_failed</c>.
    /// </summary>
    private async Task RunAsync(TenantTransaction transaction, IReadOnlyList<string> statements, MigrationId migrationId, TargetDatabase database, long started, CancellationToken cancellationToken)
    {
        var projectId = database.Project;
        await using (var strings = transaction.Command("SELECT set_config('standard_conforming_strings', 'on', true)"))
        {
            await strings.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(options.Value.Migrations.ApplyTimeout);
        for (var i = 0; i < statements.Count; i++)
        {
            if (dryRun.Active)
            {
                dryRun.RecordSql(statements[i]);
            }

            try
            {
                await using var command = transaction.Command(statements[i]);
                await command.ExecuteNonQueryAsync(bound.Token).ConfigureAwait(false);
            }
            catch (PostgresException exception)
            {
                throw await FailedAsync(transaction, i, statements.Count, exception.SqlState, exception.MessageText, migrationId, projectId, started).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw await FailedAsync(transaction, i, statements.Count, PostgresErrorCodes.QueryCanceled,
                    $"The migration ran longer than {options.Value.Migrations.ApplyTimeout} and was stopped.", migrationId, projectId, started).ConfigureAwait(false);
            }
            catch (NpgsqlException exception) when (StatementLimit.IsUnanswered(exception))
            {
                throw await FailedAsync(transaction, i, statements.Count, PostgresErrorCodes.QueryCanceled, Unanswered, migrationId, projectId, started).ConfigureAwait(false);
            }
        }

        // Spec 0039, AC-2: the SQL console login's SELECT and select policy on every table, in the same transaction, so a
        // new table has them when the apply commits. Not part of the plan, so plans and their SQL are unchanged.
        try
        {
            await ProjectSqlLogin.EnsureTablesAsync(transaction.Connection, transaction.Transaction, projectId, database.Id, bound.Token).ConfigureAwait(false);
        }
        catch (PostgresException exception)
        {
            throw await FailedAsync(transaction, statements.Count, statements.Count, exception.SqlState,
                $"Giving the SQL console read access to the tables failed: {exception.MessageText}", migrationId, projectId, started).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw await FailedAsync(transaction, statements.Count, statements.Count, PostgresErrorCodes.QueryCanceled,
                $"The migration ran longer than {options.Value.Migrations.ApplyTimeout} and was stopped.", migrationId, projectId, started).ConfigureAwait(false);
        }
        catch (NpgsqlException exception) when (StatementLimit.IsUnanswered(exception))
        {
            throw await FailedAsync(transaction, statements.Count, statements.Count, PostgresErrorCodes.QueryCanceled, Unanswered, migrationId, projectId, started).ConfigureAwait(false);
        }
    }

    private const string Unanswered = "The database did not answer within the statement's time limit, so it was stopped.";

    private async Task<ApiException> FailedAsync(TenantTransaction transaction, int statement, int count, string sqlState, string message, MigrationId migrationId, ProjectId projectId, long started)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // A stop the server did not answer broke the connection, and Postgres rolls back what it held.
        }

        if (!dryRun.Active)
        {
            Count("failed");
            metrics.Ran("failed", Stopwatch.GetElapsedTime(started));
            LogFailed(logger, migrationId, projectId, statement, sqlState);
        }

        return new ApiException(DatabaseErrors.MigrationFailed,
            $"Statement {statement} of {count} failed, so the migration rolled back and nothing changed: {message}",
            errors: [new FieldError("body", $"sql[{statement}]", sqlState, message)]);
    }

    /// <summary>The void reason of a plan <see cref="MigrationEndpoints.RefusalFor"/> refused.</summary>
    private static string VoidReasonOf(MigrationRecord? record, DateTimeOffset now) => record switch
    {
        null => ApprovalVoidReasons.PlanMissing,
        { Status: MigrationBody.Applied } => ApprovalVoidReasons.PlanApplied,
        { } planned when planned.ExpiresAt <= now => ApprovalVoidReasons.PlanExpired,
        _ => throw new InvalidOperationException("A live planned migration has no void reason."),
    };

    private static ProblemResult Stale(int baseVersion, int version) =>
        DatabaseErrors.PlanStale.Problem($"The migration was planned on schema version {baseVersion}, and the schema is at version {version} now.");

    private void Count(string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.Counted(outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied migration {MigrationId} in project {ProjectId}: version {Version}, {Statements} statements in {Milliseconds} ms")]
    private static partial void LogApplied(ILogger logger, MigrationId migrationId, ProjectId projectId, int version, int statements, double milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Migration {MigrationId} in project {ProjectId} failed at statement {Statement} with SQLSTATE {SqlState}")]
    private static partial void LogFailed(ILogger logger, MigrationId migrationId, ProjectId projectId, int statement, string sqlState);
}
