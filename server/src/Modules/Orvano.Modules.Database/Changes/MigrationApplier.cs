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
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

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
    /// Runs the plan. Answers the applied migration, or the refusal: <c>project.not_found</c>, <c>db.migration_not_found</c>,
    /// <c>db.migration_not_planned</c>, <c>db.migration_expired</c>, <c>db.plan_stale</c>, <c>db.apply_in_progress</c>.
    /// A failing statement throws <see cref="ApiException"/> with <c>db.migration_failed</c> after the rollback.
    /// </summary>
    public async Task<(MigrationBody? Applied, ProblemResult? Refusal)> ApplyAsync(ProjectId projectId, OrganizationId organizationId, MigrationId migrationId,
        IReadOnlySet<string>? buckets, CancellationToken cancellationToken)
    {
        TenantTransaction transaction;
        try
        {
            transaction = await tenants.BeginAsync(projectId, TenantAccess.Bypass, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ProjectNotProvisionedException)
        {
            return (null, ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists."));
        }

        await using (transaction)
        {
            var target = new PlanTarget(ProjectSchema.SchemaName(projectId), ProjectSchema.ApiRole(projectId), buckets);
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

                    locked = await SchemaStore.LockAsync(connection, platform, projectId, now, cancellationToken).ConfigureAwait(false);
                    record = await MigrationStore.GetAsync(connection, platform, projectId, migrationId, forUpdate: true, cancellationToken).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
            {
                return (null, DatabaseErrors.ApplyInProgress.Problem("Another migration or a project delete holds this project's schema.")
                    .WithHeader("Retry-After", "5"));
            }

            if (refusal is not null)
            {
                return (null, refusal);
            }

            refusal = MigrationEndpoints.RefusalFor(record, migrationId, now);
            if (refusal is not null)
            {
                return (null, refusal);
            }

            if (locked!.Version != record!.BaseVersion)
            {
                Count("stale");
                return (null, Stale(record.BaseVersion, locked.Version));
            }

            var operations = MigrationBody.OperationsOf(record.OperationsJson);
            var (plan, errors) = OperationValidator.Validate(record.Description, operations).Count == 0
                ? MigrationPlanner.Plan(locked.Document, operations, target)
                : (null, [new FieldError("body", "operations", "invalid", "The stored operations no longer pass the shape rules.")]);
            // Spec 0051, AC-2: a bucket deleted since the plan refuses the apply by name, not as a stale plan.
            if (errors.Count > 0 && errors.All(e => e.Code == "bucket_not_found"))
            {
                return (null, DatabaseErrors.MigrationInvalid.Problem([.. errors]));
            }

            if (plan is null || errors.Count > 0 || !plan.Statements.SequenceEqual(record.Statements, StringComparer.Ordinal))
            {
                Count("stale");
                return (null, DatabaseErrors.PlanStale.Problem(
                    $"The migration {migrationId} no longer plans to the same SQL on the current schema, so what was reviewed is not what would run."));
            }

            var started = Stopwatch.GetTimestamp();
            await RunAsync(transaction, plan.Statements, migrationId, projectId, started, cancellationToken).ConfigureAwait(false);

            var version = locked.Version + 1;
            var actor = StoredActor.From(tenant.Actor);
            await transaction.RunAsPlatformAsync(async (connection, platform) =>
            {
                await SchemaStore.SaveAsync(connection, platform, projectId, version, plan.Document, now, cancellationToken).ConfigureAwait(false);
                await MigrationStore.MarkAppliedAsync(connection, platform, projectId, migrationId, version, actor, now, cancellationToken).ConfigureAwait(false);
                await outbox.WriteAsync(connection, platform, MigrationApplied.Definition, organizationId, projectId, null,
                    new MigrationApplied(migrationId, version, record.Tables), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, platform, new AuditEntry(MigrationApplied.Type, "migration", migrationId.ToString(),
                    AuditDiff.Of([("status", MigrationBody.Planned), ("version", record.BaseVersion)], [("status", MigrationBody.Applied), ("version", version)]),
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

            var applied = record with { Status = MigrationBody.Applied, Version = version, AppliedBy = actor, AppliedAt = now };
            return (MigrationBody.From(applied, now, version), null);
        }
    }

    /// <summary>
    /// Runs each statement in order under <c>Database:Migrations:ApplyTimeout</c> for the whole loop, recording each in a
    /// dry run. A Postgres refusal, or the bound passing, rolls back and throws <c>db.migration_failed</c>.
    /// </summary>
    private async Task RunAsync(TenantTransaction transaction, IReadOnlyList<string> statements, MigrationId migrationId, ProjectId projectId, long started, CancellationToken cancellationToken)
    {
        await using (var strings = new NpgsqlCommand("SELECT set_config('standard_conforming_strings', 'on', true)", transaction.Connection, transaction.Transaction))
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
                await using var command = new NpgsqlCommand(statements[i], transaction.Connection, transaction.Transaction);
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
        }

        // Spec 0039, AC-2: the SQL console login's SELECT and select policy on every table, in the same transaction, so a
        // new table has them when the apply commits. Not part of the plan, so plans and their SQL are unchanged.
        try
        {
            await ProjectSqlLogin.EnsureTablesAsync(transaction.Connection, transaction.Transaction, projectId, bound.Token).ConfigureAwait(false);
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
    }

    private async Task<ApiException> FailedAsync(TenantTransaction transaction, int statement, int count, string sqlState, string message, MigrationId migrationId, ProjectId projectId, long started)
    {
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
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
