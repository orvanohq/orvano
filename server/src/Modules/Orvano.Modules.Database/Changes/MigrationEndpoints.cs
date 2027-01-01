using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Database.Changes;

/// <summary>Names the logger of the migration endpoints.</summary>
internal sealed class MigrationEndpointsLog;

/// <summary>
/// <c>/v1/db/{database}/migrations</c> (spec 0028, "API surface"; spec 0094 names the database): list, read, plan,
/// apply and discard. Reads for any member, changes for a developer or admin. Every <c>db_meta</c> row is read and
/// written under the project's wall, and a migration of another database answers <c>db.migration_not_found</c>.
/// </summary>
internal static partial class MigrationEndpoints
{
    public const int MaxOpenPlans = 100;

    // Spec 0035: the MCP tools' descriptions, written for a model.
    private const string PlanMigrationTool = """
        Plan a change to the project's tables. Nothing changes yet: the answer is the plan with its id (mig_...), the SQL, warnings and confirm (names a destructive plan drops). Read the warnings, then call apply_migration with the id.
        Send operations, run in order, each an object with type and its fields:
        - create_table: table. Makes the table with the system columns id, created_at, updated_at and owner_id; add your columns with add_column.
        - add_column: table, column, column_type (text, integer, decimal, boolean, datetime, json, enum, file or relation), optional required (true refuses null), unique, default (JSON of the column's type; "now" for datetime), values (for enum), references and on_delete (restrict, cascade or set_null, for relation), bucket (required for file: an existing bucket's name) and on_row_delete (keep or delete, for file; delete removes the row's file when the row is deleted, if the deleting caller may delete it).
        - rename_table: table, new_name. rename_column: table, column, new_name.
        - alter_column: table, column, then required, default or drop_default; for a file column also bucket or on_row_delete (turning on delete for an existing table is destructive).
        - drop_column: table, column. drop_table: table. Both are destructive.
        - create_index: table, columns (1 to 8), optional unique. drop_index: table, index.
        - set_rules: table, rules { read, create, update, delete } (see set_table_permissions).
        Names are lowercase snake_case. A new table is closed to everyone but admins until rules open it.
        """;

    private const string ApplyMigrationTool = """
        Apply a planned migration: send database and migration_id, the id (mig_...) that plan_migration or set_table_permissions answered. It runs in one transaction and answers the applied migration. A plan that drops data (destructive, send its confirm names) or changes permission rules without the admin scope does not run: the answer is the migration, still planned, with pending_approval {id, status, expires_at}, and a person approves or rejects it in the console. Send reason (up to 500 characters) to tell that person why. Poll with list_pending_approvals until it is approved (the change ran), rejected (read the note) or voided (plan again). A plan made before another migration applied is stale: plan it again. After applying, call describe_schema to see the result.
        """;

    public static void Map(RouteGroupBuilder migrations)
    {
        migrations.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("migration.list")
            .WithSummary("List a database's migrations, newest first. Filter by status: planned (and not expired), applied or expired.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound);

        migrations.MapGet("/{migration_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("migration.get")
            .WithSummary("Get one migration: its operations, SQL, warnings, the names to confirm, and whether it is stale or expired.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.MigrationNotFound);

        migrations.MapPost("", PlanAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("migration.plan")
            .WithSummary("Plan a schema change from typed operations. Orvano checks them against the schema and stores the SQL, warnings and names to confirm; nothing runs yet.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.MigrationInvalid, DatabaseErrors.LimitReached,
                AccessErrors.CsrfFailed)
            .McpTool("plan_migration", "Plan a migration", PlanMigrationTool);

        migrations.MapPost("/{migration_id}/apply", ApplyAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("migration.apply")
            .WithSummary("Apply a planned migration in one transaction as the project's owner role. A migration that drops something needs confirm. An agent's apply that drops data, or changes rules without the admin scope, waits for a person instead: the answer carries pending_approval and nothing runs.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.MigrationNotFound, DatabaseErrors.MigrationNotPlanned,
                DatabaseErrors.MigrationExpired, DatabaseErrors.PlanStale, DatabaseErrors.ApplyInProgress, DatabaseErrors.ConfirmationRequired,
                DatabaseErrors.MigrationFailed, DatabaseErrors.MigrationInvalid, ApprovalErrors.LimitReached, AccessErrors.CsrfFailed)
            .McpTool("apply_migration", "Apply a migration", ApplyMigrationTool, destructive: true);

        migrations.MapDelete("/{migration_id}", DiscardAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("migration.discard")
            .WithSummary("Discard a planned or expired migration that was never applied.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.MigrationNotFound, DatabaseErrors.MigrationNotPlanned,
                AccessErrors.CsrfFailed);
    }

    /// <summary>The refusal for a migration read for apply or discard, or <see langword="null"/> when it is planned and live.</summary>
    public static ProblemResult? RefusalFor(MigrationRecord? record, MigrationId id, DateTimeOffset now) => record switch
    {
        null => NotFound(id),
        { Status: MigrationBody.Applied } => DatabaseErrors.MigrationNotPlanned.Problem($"The migration {id} was already applied."),
        { } planned when planned.ExpiresAt <= now => DatabaseErrors.MigrationExpired.Problem($"The plan {id} expired at {planned.ExpiresAt:O}."),
        _ => null,
    };

    private static async Task<Results<Ok<Page<MigrationBody>>, ProblemResult>> ListAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        MigrationFilter? filter = status switch
        {
            null => null,
            MigrationBody.Planned => MigrationFilter.Planned,
            MigrationBody.Applied => MigrationFilter.Applied,
            MigrationBody.Expired => MigrationFilter.Expired,
            _ => (MigrationFilter)(-1),
        };
        if (filter == (MigrationFilter)(-1))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "status", "invalid_value", "status is planned, applied or expired."));
        }

        (DateTimeOffset, Guid)? before = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !MigrationId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = (at, id.Value);
        }

        var projectId = ProjectOf(tenant);
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
        var rows = await MigrationStore.ListAsync(connection, transaction, projectId, target.Id, filter, now, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => MigrationBody.From(r, now, schema.Version))], m => [m.CreatedAt, m.Id.ToString()]));
    }

    private static async Task<Results<Ok<MigrationBody>, ProblemResult>> GetAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        [FromRoute(Name = "migration_id")] MigrationId migrationId,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
        var record = InDatabase(await MigrationStore.GetAsync(connection, transaction, projectId, migrationId, forUpdate: false, cancellationToken).ConfigureAwait(false), target);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return record is null ? NotFound(migrationId) : TypedResults.Ok(MigrationBody.From(record, time.GetUtcNow(), schema.Version));
    }

    private static async Task<Results<Created<MigrationBody>, ProblemResult>> PlanAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        PlanMigrationRequest request,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IFileReferences files,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        DatabaseMetrics metrics,
        IOptions<DatabaseModuleOptions> options,
        TimeProvider time,
        ILogger<MigrationEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = await databases.ResolveAsync(ProjectOf(tenant), databaseName, cancellationToken).ConfigureAwait(false);
        return await PlanOperationsAsync(target, request.Description, request.Operations, static errors => errors, tenant, dataSource, files, projects, outbox, audit, committer,
            dryRun, metrics, options, time, logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The plan core <c>migration.plan</c> and <c>table.plan_rules</c> share (spec 0035, AC-12): the same checks, limits,
    /// event, audit row and answer. <paramref name="fields"/> renames the field errors for the caller's body.
    /// </summary>
    public static async Task<Results<Created<MigrationBody>, ProblemResult>> PlanOperationsAsync(
        TargetDatabase target,
        string? description,
        IReadOnlyList<MigrationOperation> operations,
        Func<IReadOnlyList<FieldError>, IReadOnlyList<FieldError>> fields,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IFileReferences? files,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        DatabaseMetrics metrics,
        IOptions<DatabaseModuleOptions> options,
        TimeProvider time,
        ILogger<MigrationEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(target);
        var request = new PlanMigrationRequest { Description = description, Operations = operations };
        var shape = OperationValidator.Validate(request.Description, request.Operations);
        if (shape.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. fields(shape)]);
        }

        var (projectId, organizationId) = TenantOf(tenant);
        // Spec 0051, AC-2: Storage answers which buckets exist before this transaction opens; the planner stays pure.
        var buckets = await FindBucketsAsync(files, projectId, request.Operations, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        // default has no databases row and is never deleted; any other database is held so a delete cannot slip in.
        if (!target.IsDefault && !await DatabaseStore.HoldAsync(connection, transaction, projectId, target.Id, cancellationToken).ConfigureAwait(false))
        {
            return DatabaseErrors.DatabaseNotFound.Problem($"The database {target.Name} was deleted.", "List the project's databases to see what exists.");
        }

        var schema = await SchemaStore.ReadAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
        if (await MigrationStore.CountOpenAsync(connection, transaction, projectId, target.Id, schema.Version, now, cancellationToken).ConfigureAwait(false) >= MaxOpenPlans)
        {
            return DatabaseErrors.LimitReached.Problem($"The database {target.Name} already has {MaxOpenPlans} open plans.");
        }

        var planTarget = new PlanTarget(ProjectSchema.SchemaName(projectId, target.Id), ProjectSchema.ApiRole(projectId), buckets);
        var (plan, errors) = MigrationPlanner.Plan(schema.Document, request.Operations, planTarget);
        if (plan is null)
        {
            return DatabaseErrors.MigrationInvalid.Problem([.. fields(errors)]);
        }

        var record = new MigrationRecord(
            MigrationId.New(),
            MigrationBody.Planned,
            request.Description,
            MigrationBody.ToJson(plan.Operations),
            plan.Statements,
            MigrationBody.ToJson(plan.Warnings),
            plan.Confirm,
            plan.Tables,
            schema.Version,
            null,
            StoredActor.From(tenant.Actor),
            null,
            now,
            now + options.Value.Migrations.PlanLifetime,
            null,
            null,
            target.Id);
        await MigrationStore.InsertAsync(connection, transaction, projectId, record, cancellationToken).ConfigureAwait(false);
        var destructive = plan.Confirm.Count > 0;
        await outbox.WriteAsync(connection, transaction, MigrationPlanned.Definition, organizationId, projectId, null,
            new MigrationPlanned(record.Id, schema.Version, destructive, plan.Operations.Count, target.Id, target.Name), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(MigrationPlanned.Type, "migration", record.Id.ToString(),
            AuditDiff.Of(null, [("id", record.Id.ToString()), ("description", request.Description), ("operation_count", plan.Operations.Count), ("destructive", destructive), ("database", target.Name)]),
            organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.Counted("planned");
            LogPlanned(logger, record.Id, projectId, plan.Operations.Count, plan.Statements.Count);
        }

        return ApiResults.Created($"/v1/db/{target.Name}/migrations/{record.Id}", MigrationBody.From(record, now, schema.Version));
    }

    private static async Task<Results<Ok<MigrationBody>, ProblemResult>> ApplyAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        [FromRoute(Name = "migration_id")] MigrationId migrationId,
        ApplyMigrationRequest request,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IFileReferences files,
        MigrationApplier applier,
        IApprovalRequests approvals,
        IDryRunContext dryRun,
        IHttpContextAccessor http,
        DatabaseMetrics metrics,
        TimeProvider time,
        ILogger<MigrationEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        // Spec 0061, AC-1 and AC-2: the body first, for any caller, before anything is read.
        var (reason, reasonError) = ApprovalText.Check(request.Reason, "reason");
        if (reasonError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "reason", "invalid", reasonError));
        }

        var (projectId, organizationId) = TenantOf(tenant);
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        MigrationRecord? record;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            record = InDatabase(await MigrationStore.GetAsync(connection, transaction, projectId, migrationId, forUpdate: false, cancellationToken).ConfigureAwait(false), target);
            if (record is null)
            {
                await EnsureExistsAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (RefusalFor(record, migrationId, time.GetUtcNow()) is { } refusal)
        {
            return refusal;
        }

        var sent = (request.Confirm ?? []).ToHashSet(StringComparer.Ordinal);
        if (!sent.SetEquals(record!.Confirm))
        {
            return record.Confirm.Count == 0
                ? DatabaseErrors.ConfirmationRequired.Problem("This migration drops nothing, so confirm must be empty or left out.", "Leave confirm out.")
                : DatabaseErrors.ConfirmationRequired.Problem(
                    $"This migration drops {string.Join(", ", record.Confirm)}. Send exactly those names in confirm.",
                    $"Send \"confirm\": [{string.Join(", ", record.Confirm.Select(c => $"\"{c}\""))}].");
        }

        // Spec 0033, AC-15 and spec 0061, AC-1: an agent plans anything, but a plan that drops data, or, unless the agent
        // holds admin, changes permission rules, waits for a person instead of running.
        if (tenant.Actor.Type == ActorType.Agent && AgentRefusalFor(record, http.HttpContext?.CallerScopesOf()) is { } waits)
        {
            var context = http.HttpContext ?? throw new InvalidOperationException("An agent's apply ran outside a request.");
            var agent = ApprovalAgents.From(context, tenant);
            var ticket = await approvals.RequestAsync(MigrationApprovals.RequestFor(record, reason, agent), cancellationToken).ConfigureAwait(false);
            if (ticket.Created && !dryRun.Active)
            {
                metrics.AgentApplyQueued(waits);
                LogAgentApplyQueued(logger, migrationId, ticket.Id, waits);
            }

            var current = await CurrentVersionAsync(dataSource, target, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(MigrationBody.From(record, time.GetUtcNow(), current) with
            {
                PendingApproval = new PendingApprovalBody(ticket.Id, ticket.Status, ticket.ExpiresAt),
            });
        }

        // Spec 0051, AC-2: the buckets are asked again before the apply takes the schema lock.
        var buckets = await FindBucketsAsync(files, projectId, MigrationBody.OperationsOf(record.OperationsJson), cancellationToken).ConfigureAwait(false);
        var outcome = await applier.ApplyAsync(target, organizationId, migrationId, buckets, approval: null, cancellationToken).ConfigureAwait(false);
        if (outcome.Applied is null && await databases.IsGoneAsync(target, cancellationToken).ConfigureAwait(false))
        {
            throw DatabaseDirectory.NotFound(target.Name);
        }

        return outcome.Applied is { } applied ? TypedResults.Ok(applied) : outcome.Refusal!;
    }

    private static async Task<Results<NoContent, ProblemResult>> DiscardAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DatabaseDirectory databases,
        [FromRoute(Name = "migration_id")] MigrationId migrationId,
        ITenantContext tenant,
        NpgsqlDataSource dataSource,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        DatabaseMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var (projectId, organizationId) = TenantOf(tenant);
        var target = await databases.ResolveAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var record = InDatabase(await MigrationStore.GetAsync(connection, transaction, projectId, migrationId, forUpdate: true, cancellationToken).ConfigureAwait(false), target);
        if (record is null)
        {
            await EnsureExistsAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
            return NotFound(migrationId);
        }

        if (record.Status == MigrationBody.Applied)
        {
            return DatabaseErrors.MigrationNotPlanned.Problem($"The migration {migrationId} was applied, and an applied migration stays in the history.");
        }

        await MigrationStore.DeleteAsync(connection, transaction, projectId, migrationId, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, MigrationDiscarded.Definition, organizationId, projectId, null,
            new MigrationDiscarded(migrationId, target.Id, target.Name), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(MigrationDiscarded.Type, "migration", migrationId.ToString(),
            AuditDiff.Of([("id", migrationId.ToString()), ("status", MigrationBody.Planned), ("database", target.Name)], null), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.Counted("discarded");
        }

        return ApiResults.NoContent();
    }

    /// <summary>The bucket names the operations send that exist in the project, or <see langword="null"/> when they send none.</summary>
    internal static async Task<IReadOnlySet<string>?> FindBucketsAsync(IFileReferences? files, ProjectId projectId, IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken)
    {
        var names = operations.Where(o => o.Bucket is not null).Select(o => o.Bucket!).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0 || files is null)
        {
            return null;
        }

        return await files.FindBucketsAsync(projectId, names, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Why an agent's apply of this plan waits for a person (spec 0033, AC-15; spec 0061): <c>destructive</c> when it drops
    /// data, <c>rules</c> when it holds a <c>set_rules</c> operation and the agent lacks <c>admin</c>, else <see langword="null"/>.
    /// </summary>
    internal static string? AgentRefusalFor(MigrationRecord record, IReadOnlySet<string>? scopes)
    {
        if (record.Confirm.Count > 0)
        {
            return "destructive";
        }

        return scopes?.Contains(PermissionScopes.Admin) != true && MigrationBody.OperationsOf(record.OperationsJson).Any(o => o.Type == OperationTypes.SetRules)
            ? "rules"
            : null;
    }

    /// <summary>For a migration that is not there: <c>db.database_not_found</c> when its database was deleted after its name was resolved (spec 0094, AC-11).</summary>
    private static async Task EnsureExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TargetDatabase target, CancellationToken cancellationToken)
    {
        if (await DatabaseDirectory.NameOfAsync(connection, transaction, target.Project, target.Id, cancellationToken).ConfigureAwait(false) is null)
        {
            throw DatabaseDirectory.NotFound(target.Name);
        }
    }

    private static ProblemResult NotFound(MigrationId id) =>
        DatabaseErrors.MigrationNotFound.Problem($"This database has no migration {id}.");

    /// <summary>The migration when it belongs to <paramref name="target"/>, else null: a migration ID is global (spec 0094, AC-13).</summary>
    private static MigrationRecord? InDatabase(MigrationRecord? record, TargetDatabase target) =>
        record is not null && record.DatabaseId == target.Id ? record : null;

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private static (ProjectId ProjectId, OrganizationId OrganizationId) TenantOf(ITenantContext tenant) =>
        (ProjectOf(tenant), tenant.OrganizationId ?? throw new InvalidOperationException("A caller in a project has an organization."));

    /// <summary>The schema's current version, read without a lock.</summary>
    private static async Task<int> CurrentVersionAsync(NpgsqlDataSource dataSource, TargetDatabase target, CancellationToken cancellationToken)
    {
        var projectId = target.Project;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, target, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return schema.Version;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "An agent's apply of migration {MigrationId} waits on approval {ApprovalId}: {Reason}")]
    private static partial void LogAgentApplyQueued(ILogger logger, MigrationId migrationId, ApprovalId approvalId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Planned migration {MigrationId} in project {ProjectId}: {Operations} operations, {Statements} statements")]
    private static partial void LogPlanned(ILogger logger, MigrationId migrationId, ProjectId projectId, int operations, int statements);
}
