using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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
using Orvano.Infrastructure.Versions;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Backups.Endpoints;

/// <summary>Who asked for a backup.</summary>
/// <param name="Type"><c>account</c> (a person in the console or the CLI), <c>agent_token</c>, or <c>cli</c> (the server command on the machine).</param>
/// <param name="Id">The account's or agent token's ID, or <see langword="null"/> for <c>cli</c>.</param>
internal sealed record BackupRequesterBody(string Type, string? Id);

/// <summary>One backup run.</summary>
/// <param name="Id">The backup's ID.</param>
/// <param name="Kind"><c>nightly</c>, <c>manual</c>, <c>pre_restore</c> (taken just before a restore), <c>pre_upgrade</c> (taken just before an upgrade) or <c>project</c>.</param>
/// <param name="Status"><c>queued</c>, <c>running</c>, <c>succeeded</c> or <c>failed</c>.</param>
/// <param name="Target">Where it is kept: <c>local</c> or <c>s3</c>.</param>
/// <param name="CreatedAt">When it was asked for.</param>
/// <param name="StartedAt">When it started, or <see langword="null"/> while queued.</param>
/// <param name="FinishedAt">When it ended, or <see langword="null"/> while open.</param>
/// <param name="ExpiresAt">When the retention deletes it, for a backup that succeeded; else <see langword="null"/>.</param>
/// <param name="TotalBytes">Its size on the target, for a backup that succeeded.</param>
/// <param name="DatabaseBytes">The encrypted database dump's size, for a backup that succeeded.</param>
/// <param name="FilesBytes">The encrypted folder archives' size together, for a backup that succeeded.</param>
/// <param name="OrvanoVersion">The Orvano version that made it.</param>
/// <param name="FailureReason">Why it failed: <c>timeout</c>, <c>interrupted</c>, <c>dump_failed</c>, <c>target_unavailable</c>, <c>target_unwritable</c>, <c>fence_busy</c>, <c>out_of_space</c> or <c>internal</c>; else <see langword="null"/>.</param>
/// <param name="RequestedBy">Who asked for it, or <see langword="null"/> for the nightly schedule and Orvano itself.</param>
/// <param name="RestoreCommand">The command that restores the whole instance from it, for an instance backup that succeeded; else <see langword="null"/>.</param>
internal sealed record BackupBody(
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
    string? RestoreCommand)
{
    public static BackupBody From(BackupRun run) => new(
        run.Id, run.Kind, run.Status, run.Target, run.CreatedAt, run.StartedAt, run.FinishedAt, run.ExpiresAt,
        run.TotalBytes, run.DatabaseBytes, run.FilesBytes, run.OrvanoVersion, run.FailureReason,
        run.RequestedBy is { } by ? new BackupRequesterBody(by.Type, by.Id) : null,
        run.IsInstance && run.Status == RunStatuses.Succeeded ? RestoreCommands.Instance(run.Id) : null);
}

/// <summary>The instance's backup settings and its newest runs.</summary>
/// <param name="Enabled">Whether the nightly backup runs (<c>Backups:Enabled</c>).</param>
/// <param name="Target">Where backups are kept: <c>local</c> or <c>s3</c>.</param>
/// <param name="Location">The folder on the server's disk, or <c>s3://bucket/prefix</c>. Never a credential.</param>
/// <param name="Schedule">The nightly backup's cron line.</param>
/// <param name="TimeZone">The IANA time zone the schedule runs in.</param>
/// <param name="RetentionDays">How many days a backup is kept.</param>
/// <param name="NextRunAt">When the nightly backup runs next, or <see langword="null"/> while backups are off.</param>
/// <param name="Running">The queued or running backup, or <see langword="null"/>.</param>
/// <param name="LastSucceeded">The newest instance backup that succeeded, or <see langword="null"/>.</param>
/// <param name="LastFailed">The newest instance backup that failed, or <see langword="null"/>.</param>
internal sealed record BackupStatusBody(
    bool Enabled,
    string Target,
    string Location,
    string Schedule,
    string TimeZone,
    int RetentionDays,
    DateTimeOffset? NextRunAt,
    BackupBody? Running,
    BackupBody? LastSucceeded,
    BackupBody? LastFailed);

/// <summary>The commands a backup's answers print.</summary>
internal static class RestoreCommands
{
    public static string Instance(BackupId id) => $"sudo orvano server restore --backup {id}";
}

/// <summary>
/// <c>/v1/backups</c> (spec 0092, AC-9): the instance's backup status, its runs and Back up now. Admins only, no project,
/// no agent mark and no MCP tool: an instance backup holds every project.
/// </summary>
internal static class BackupEndpoints
{
    public static void Map(RouteGroupBuilder backups)
    {
        backups.MapGet("/status", StatusAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("backup.get_status")
            .WithSummary("Get the instance's backup settings, the next nightly run, the backup running now and the newest that succeeded and failed.");

        backups.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("backup.list")
            .WithSummary("List the instance's backups (nightly, manual, pre_restore and pre_upgrade), newest first.");

        backups.MapGet("/{backup_id}", GetAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("backup.get")
            .WithSummary("Get one instance backup, with the command that restores the instance from it.")
            .WithErrors(BackupsErrors.NotFound);

        backups.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("backup.create")
            .WithSummary("Back up the whole instance now (kind manual). The answer is the queued run; it runs in the background.")
            .WithErrors(BackupsErrors.InProgress, BackupsErrors.Disabled, AccessErrors.CsrfFailed);
    }

    private static async Task<Ok<BackupStatusBody>> StatusAsync(NpgsqlDataSource database, IOptions<BackupsOptions> options, TimeProvider time, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var running = await RunStore.NewestOpenAsync(connection, cancellationToken).ConfigureAwait(false);
        var succeeded = await RunStore.NewestInstanceAsync(connection, RunStatuses.Succeeded, cancellationToken).ConfigureAwait(false);
        var failed = await RunStore.NewestInstanceAsync(connection, RunStatuses.Failed, cancellationToken).ConfigureAwait(false);
        var next = settings.Enabled ? settings.ParsedSchedule.Next(time.GetUtcNow()) : null;
        return TypedResults.Ok(new BackupStatusBody(settings.Enabled, settings.Target, settings.Location, settings.Schedule, settings.TimeZone, settings.RetentionDays,
            next, running is null ? null : BackupBody.From(running), succeeded is null ? null : BackupBody.From(succeeded), failed is null ? null : BackupBody.From(failed)));
    }

    private static async Task<Ok<Page<BackupBody>>> ListAsync(PageRequest page, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await RunStore.ListInstanceAsync(connection, After(page), page.Limit + 1, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(BackupBody.From)], b => [b.CreatedAt, b.Id.ToString()]));
    }

    private static async Task<Results<Ok<BackupBody>, ProblemResult>> GetAsync(
        [Microsoft.AspNetCore.Mvc.FromRoute(Name = "backup_id")] BackupId backupId, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var run = await RunStore.FindAsync(connection, null, backupId, cancellationToken).ConfigureAwait(false);
        return run is { IsInstance: true } ? TypedResults.Ok(BackupBody.From(run)) : BackupsErrors.NotFound.Problem();
    }

    private static async Task<Results<Created<BackupBody>, ProblemResult>> CreateAsync(
        NpgsqlDataSource database,
        IOptions<BackupsOptions> options,
        IBackupTarget target,
        ITenantContext tenant,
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

        var now = time.GetUtcNow();
        var run = new BackupRun(BackupId.New(), BackupKinds.Manual, null, RunStatuses.Queued, target.Name, Requester(tenant.Actor),
            now, null, null, null, null, null, null, OrvanoVersion.Current, null, null);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await BackupRequests.RefuseAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        await RunStore.InsertAsync(connection, transaction, run, cancellationToken).ConfigureAwait(false);
        await jobs.EnqueueAsync(connection, transaction, BackupJobs.Run, new RunBackup(run.Id), null, cancellationToken).ConfigureAwait(false);
        await BackupRequests.WriteRequestedAsync(outbox, audit, connection, transaction, run, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/backups/{run.Id}", BackupBody.From(run));
    }

    /// <summary>The keyset after which a page starts, from its cursor.</summary>
    internal static (DateTimeOffset CreatedAt, Guid Id)? After(PageRequest page)
    {
        if (page.AfterKeys(2) is not { } keys)
        {
            return null;
        }

        if (keys[0].ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            || keys[1].ValueKind != JsonValueKind.String
            || !BackupId.TryParse(keys[1].GetString(), null, out var id))
        {
            throw PageRequest.InvalidCursor();
        }

        return (at, id.Value);
    }

    /// <summary>The requester a run records for the caller: a person's account or an agent token.</summary>
    internal static RequestedBy? Requester(Actor actor) => actor.Type switch
    {
        ActorType.Account when actor.Id is { } id => new RequestedBy("account", AccountId.From(id).ToString()),
        ActorType.Agent when actor.Id is { } id => new RequestedBy("agent_token", AgentTokenId.From(id).ToString()),
        _ => null,
    };
}

/// <summary>The checks and the event every backup or restore request shares (spec 0092, AC-6).</summary>
internal static class BackupRequests
{
    /// <summary>
    /// Takes the request lock for the transaction, then answers <c>409</c> <c>backup.in_progress</c> when any backup or
    /// restore is queued or running, so a request never queues behind another.
    /// </summary>
    public static async Task<ProblemResult?> RefuseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await BackupsSql.LockAsync(connection, transaction, BackupLocks.Request, cancellationToken).ConfigureAwait(false);
        return await RunStore.AnyOpenAsync(connection, transaction, cancellationToken).ConfigureAwait(false) ? BackupsErrors.InProgress.Problem() : null;
    }

    /// <summary><c>backup.requested</c> and its audit row, actor the caller.</summary>
    public static async Task WriteRequestedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction, BackupRun run, CancellationToken cancellationToken)
    {
        var payload = new BackupChanged(run.Id, run.Kind, run.Target, run.ProjectId);
        await outbox.WriteAsync(connection, transaction, BackupChanged.Requested, null, run.ProjectId, null, payload, run.CreatedAt, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(BackupChanged.RequestedType, "backup", run.Id.ToString(),
            AuditDiff.Of(null, [("kind", run.Kind), ("target", run.Target)]), null, run.ProjectId, run.CreatedAt), cancellationToken).ConfigureAwait(false);
    }
}
