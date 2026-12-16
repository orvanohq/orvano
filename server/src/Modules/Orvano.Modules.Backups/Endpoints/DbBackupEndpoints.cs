using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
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
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Backups.Endpoints;

/// <summary>A backup that holds this project's rows.</summary>
/// <param name="Id">The backup's ID.</param>
/// <param name="Kind"><c>project</c> (this project alone), <c>pre_restore</c> (taken just before a restore), or <c>nightly</c>, <c>manual</c> or <c>pre_upgrade</c> (the whole instance).</param>
/// <param name="Status">Always <c>succeeded</c> in the list; <c>queued</c>, <c>running</c> or <c>failed</c> for a project backup just asked for.</param>
/// <param name="Target">Where it is kept: <c>local</c> or <c>s3</c>.</param>
/// <param name="CreatedAt">When it was asked for.</param>
/// <param name="StartedAt">When it started, or <see langword="null"/> while queued.</param>
/// <param name="FinishedAt">When it ended, or <see langword="null"/> while open.</param>
/// <param name="ExpiresAt">When the retention deletes it, for a backup that succeeded.</param>
/// <param name="TotalBytes">Its size on the target, for a project backup; <see langword="null"/> for an instance backup, whose part for one project is not separable.</param>
/// <param name="DatabaseBytes">The encrypted dump's size, for a project backup; else <see langword="null"/>.</param>
/// <param name="FilesBytes">Always 0 for a project backup (it holds no files); <see langword="null"/> for an instance backup.</param>
/// <param name="OrvanoVersion">The Orvano version that made it.</param>
/// <param name="FailureReason">Why it failed, or <see langword="null"/>.</param>
/// <param name="RequestedBy">Who asked for it, or <see langword="null"/> for the schedule and Orvano itself.</param>
/// <param name="SchemaMatches">Whether this project's tables still match the backup's (the same tables, columns, types and constraints). Rows restore only when they do.</param>
/// <param name="Restorable">Whether an admin may restore from it now: the tables match, it has not expired and its key is configured.</param>
internal sealed record DbBackupBody(
    BackupId Id,
    string Kind,
    string Status,
    string Target,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? ExpiresAt,
    long? TotalBytes,
    long? DatabaseBytes,
    long? FilesBytes,
    string OrvanoVersion,
    string? FailureReason,
    BackupRequesterBody? RequestedBy,
    bool SchemaMatches,
    bool Restorable)
{
    public static DbBackupBody From(BackupRun run, bool schemaMatches, bool restorable)
    {
        var project = run.Kind == BackupKinds.Project || run.ProjectId is not null;
        return new(run.Id, run.Kind, run.Status, run.Target, run.CreatedAt, run.StartedAt, run.FinishedAt, run.ExpiresAt,
            project ? run.TotalBytes : null, project ? run.DatabaseBytes : null, project ? run.FilesBytes : null, run.OrvanoVersion, run.FailureReason,
            run.RequestedBy is { } by ? new BackupRequesterBody(by.Type, by.Id) : null, schemaMatches, restorable);
    }
}

/// <summary>One restore of a project's rows.</summary>
/// <param name="Id">The restore's ID.</param>
/// <param name="BackupId">The backup it restores from, or <see langword="null"/> once that backup expired.</param>
/// <param name="SafetyBackupId">The backup of the rows it replaced, once taken.</param>
/// <param name="Status"><c>queued</c>, <c>running</c>, <c>succeeded</c> or <c>failed</c>.</param>
/// <param name="CreatedAt">When it was asked for.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="FinishedAt">When it ended.</param>
/// <param name="Tables">The tables loaded, once it succeeded.</param>
/// <param name="Rows">The rows loaded, once it succeeded.</param>
/// <param name="FailureReason">Why it failed: <c>schema_changed</c>, <c>privileges</c>, <c>safety_backup_failed</c>, <c>download_failed</c>, <c>key_missing</c>, <c>load_failed</c>, <c>timeout</c>, <c>interrupted</c> or <c>internal</c>.</param>
/// <param name="RequestedBy">The admin's account that asked for it.</param>
/// <param name="ReplacedTables">In the answer to the request (and its dry run) only: the project's tables whose rows are all replaced, as <c>&lt;database&gt;.&lt;table&gt;</c> (<c>default.posts</c>), <c>default</c> first, then by database name (spec 0094, AC-21). A backup of their current rows is taken first. Else <see langword="null"/>.</param>
internal sealed record DbRestoreBody(
    RestoreId Id,
    BackupId? BackupId,
    BackupId? SafetyBackupId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int? Tables,
    long? Rows,
    string? FailureReason,
    AccountId RequestedBy,
    IReadOnlyList<string>? ReplacedTables)
{
    public static DbRestoreBody From(ProjectRestore restore, IReadOnlyList<string>? replacedTables = null) => new(restore.Id, restore.BackupId, restore.SafetyBackupId,
        restore.Status, restore.CreatedAt, restore.StartedAt, restore.FinishedAt, restore.Tables, restore.Rows, restore.FailureReason, restore.RequestedBy, replacedTables);
}

/// <summary>
/// <c>/v1/db/backups</c> and <c>/v1/db/restores</c> (spec 0092, AC-10 and AC-11): a project's backups, Back up now for
/// developers and agents, and the rows restore for admin people only (no agent mark, no MCP tool).
/// </summary>
internal static class DbBackupEndpoints
{
    private const string ListTool = """
        List the backups that hold this project's database rows, newest first: its own project backups and every instance backup. A backup holds every database of the project. Each says whether the tables of every database still match it (schema_matches; creating or deleting a database changes that too) and whether a person could restore from it now (restorable). Restoring is for admin people in the console or CLI only; an agent cannot restore.
        """;

    private const string CreateTool = """
        Back up this project's database rows now (kind project). The answer is the queued backup; it runs in the background, and list_database_backups shows it once it succeeded. Answers backup.in_progress while another backup or restore runs.
        """;

    public static void Map(RouteGroupBuilder db)
    {
        var backups = db.MapGroup("/backups");
        backups.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("db_backup.list")
            .WithSummary("List the backups that hold this project's rows, newest first, with whether its tables still match each.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_database_backups", "List database backups", ListTool);

        backups.MapGet("/{backup_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.DatabaseRead)
            .WithName("db_backup.get")
            .WithSummary("Get one backup that holds this project's rows.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, BackupsErrors.NotFound);

        backups.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.DatabaseWrite)
            .WithName("db_backup.create")
            .WithSummary("Back up this project's rows now (kind project). The answer is the queued run; it runs in the background.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, BackupsErrors.InProgress, BackupsErrors.Disabled, AccessErrors.CsrfFailed)
            .McpTool("create_database_backup", "Back up the database", CreateTool);

        backups.MapPost("/{backup_id}/restore", RestoreAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("db_backup.restore")
            .WithSummary("Replace every row of this project's tables with the rows in a backup, after a backup of the current rows. The answer lists the tables replaced; a dry run answers the same and stores nothing.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, BackupsErrors.NotFound, BackupsErrors.SchemaChanged, BackupsErrors.InProgress,
                BackupsErrors.KeyMissing, AccessErrors.CsrfFailed);

        db.MapGroup("/restores").MapGet("/{restore_id}", GetRestoreAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("db_restore.get")
            .WithSummary("Get one restore of this project's rows: its status and, once it ended, the tables and rows loaded or why it failed.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, BackupsErrors.RestoreNotFound);
    }

    private static async Task<Ok<Page<DbBackupBody>>> ListAsync(PageRequest page, ITenantContext tenant, NpgsqlDataSource database, ISchemaFingerprint fingerprints,
        BackupKeys keys, TimeProvider time, CancellationToken cancellationToken)
    {
        var project = tenant.ProjectId!.Value;
        List<(BackupRun Run, string? Fingerprint)> rows;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await RunStore.ListForProjectAsync(connection, project, BackupEndpoints.After(page), page.Limit + 1, cancellationToken).ConfigureAwait(false);
        }

        var current = await fingerprints.ComputeAsync(project, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var bodies = rows.Select(r => Body(r.Run, r.Fingerprint, current, keys, now)).ToList();
        return TypedResults.Ok(page.ToPage(bodies, b => [b.CreatedAt, b.Id.ToString()]));
    }

    private static async Task<Results<Ok<DbBackupBody>, ProblemResult>> GetAsync([FromRoute(Name = "backup_id")] BackupId backupId, ITenantContext tenant,
        NpgsqlDataSource database, ISchemaFingerprint fingerprints, BackupKeys keys, TimeProvider time, CancellationToken cancellationToken)
    {
        var project = tenant.ProjectId!.Value;
        BackupRun? run;
        string? fingerprint = null;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await RunStore.FindForProjectAsync(connection, null, project, backupId, cancellationToken).ConfigureAwait(false) is { } held)
            {
                (run, fingerprint) = held;
            }
            else
            {
                // A project backup just asked for, still queued, running or failed, has no fingerprint row yet.
                run = await RunStore.FindAsync(connection, null, backupId, cancellationToken).ConfigureAwait(false);
                if (run is null || run.Kind != BackupKinds.Project || run.ProjectId != project)
                {
                    return BackupsErrors.NotFound.Problem();
                }
            }
        }

        var current = await fingerprints.ComputeAsync(project, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(Body(run, fingerprint, current, keys, time.GetUtcNow()));
    }

    private static async Task<Results<Created<DbBackupBody>, ProblemResult>> CreateAsync(
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOptions<BackupsOptions> options,
        IBackupTarget target,
        IJobQueue jobs,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return BackupsErrors.Disabled.Problem();
        }

        var project = tenant.ProjectId!.Value;
        var run = new BackupRun(BackupId.New(), BackupKinds.Project, project, RunStatuses.Queued, target.Name, BackupEndpoints.Requester(tenant.Actor),
            time.GetUtcNow(), null, null, null, null, null, null, OrvanoVersion.Current, null, null);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await BackupRequests.RefuseAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        await RunStore.InsertAsync(connection, transaction, run, cancellationToken).ConfigureAwait(false);
        await jobs.EnqueueAsync(connection, transaction, BackupJobs.Run, new RunBackup(run.Id), new EnqueueOptions { ProjectId = project }, cancellationToken).ConfigureAwait(false);
        await BackupRequests.WriteRequestedAsync(outbox, audit, connection, transaction, run, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/db/backups/{run.Id}", DbBackupBody.From(run, schemaMatches: true, restorable: false));
    }

    private static async Task<Results<Created<DbRestoreBody>, ProblemResult>> RestoreAsync(
        [FromRoute(Name = "backup_id")] BackupId backupId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        ISchemaFingerprint fingerprints,
        IProjectRowsRestore rows,
        BackupKeys keys,
        IJobQueue jobs,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var project = tenant.ProjectId!.Value;
        if (tenant.Actor is not { Type: ActorType.Account, Id: { } accountGuid })
        {
            return PlatformErrors.AuthForbidden.Problem();
        }

        var now = time.GetUtcNow();
        var current = await fingerprints.ComputeAsync(project, cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await RunStore.FindForProjectAsync(connection, transaction, project, backupId, cancellationToken).ConfigureAwait(false) is not { } held
            || held.Run.ExpiresAt is not { } expires || expires <= now)
        {
            return BackupsErrors.NotFound.Problem();
        }

        if (held.Fingerprint != current)
        {
            return BackupsErrors.SchemaChanged.Problem();
        }

        if (await BackupRequests.RefuseAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (held.Run.MasterKeyId is not { } keyId || !keys.IsConfigured(keyId))
        {
            return BackupsErrors.KeyMissing.Problem();
        }

        // A dry run runs all of this and the pipeline rolls the transaction back, so it stores and queues nothing.
        var tables = await rows.TableNamesAsync(project, cancellationToken).ConfigureAwait(false);
        var restore = new ProjectRestore(RestoreId.New(), project, backupId, null, RunStatuses.Queued, AccountId.From(accountGuid), now, null, null, null, null, null);
        await RestoreStore.InsertAsync(connection, transaction, restore, cancellationToken).ConfigureAwait(false);
        await jobs.EnqueueAsync(connection, transaction, BackupJobs.RestoreProject, new RestoreProject(restore.Id), new EnqueueOptions { ProjectId = project },
            cancellationToken).ConfigureAwait(false);
        var payload = new DbRestoreChanged(restore.Id, backupId);
        await outbox.WriteAsync(connection, transaction, DbRestoreChanged.Requested, null, project, null, payload, now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(DbRestoreChanged.RequestedType, "db_restore", restore.Id.ToString(),
            AuditDiff.Of(null, [("backup_id", backupId.ToString())]), null, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/db/restores/{restore.Id}", DbRestoreBody.From(restore, tables));
    }

    private static async Task<Results<Ok<DbRestoreBody>, ProblemResult>> GetRestoreAsync([FromRoute(Name = "restore_id")] RestoreId restoreId, ITenantContext tenant,
        NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var restore = await RestoreStore.FindAsync(connection, null, tenant.ProjectId!.Value, restoreId, cancellationToken).ConfigureAwait(false);
        return restore is null ? BackupsErrors.RestoreNotFound.Problem() : TypedResults.Ok(DbRestoreBody.From(restore));
    }

    private static DbBackupBody Body(BackupRun run, string? fingerprint, string current, BackupKeys keys, DateTimeOffset now)
    {
        var matches = fingerprint is not null && fingerprint == current;
        var restorable = matches && run.Status == RunStatuses.Succeeded && run.ExpiresAt > now && run.MasterKeyId is { } id && keys.IsConfigured(id);
        return DbBackupBody.From(run, matches, restorable);
    }
}
