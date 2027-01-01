using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary>The payload of <c>sites.domains.release</c>: the verified holder to check and the claimant to check after.</summary>
internal sealed record DomainRelease(DomainId HolderId, ProjectId HolderProjectId, DomainId ClaimantId);

/// <summary>The payload of <c>sites.detach_function</c>: a deleted function's domains to detach.</summary>
internal sealed record DetachFunction(ProjectId ProjectId, FunctionId FunctionId);

/// <summary>The custom domain jobs (spec 0083, AC-6 and AC-12).</summary>
internal static class DomainJobs
{
    /// <summary>Every five minutes, UTC.</summary>
    public const string CheckCron = "*/5 * * * *";

    public static readonly JobDefinition<NoPayload> Check = new("sites.domains.check", DomainJsonContext.Default.NoPayload,
        new JobOptions { MaxAttempts = 1, Timeout = TimeSpan.FromMinutes(30) });

    /// <summary>One try: a release that finds nothing definite changes nothing, and the claimant may verify again.</summary>
    public static readonly JobDefinition<DomainRelease> Release = new("sites.domains.release", DomainJsonContext.Default.DomainRelease,
        new JobOptions { MaxAttempts = 1, Timeout = TimeSpan.FromMinutes(1) });

    public static readonly JobDefinition<DetachFunction> DetachFunction = new("sites.detach_function", DomainJsonContext.Default.DetachFunction,
        new JobOptions { MaxAttempts = 20 });
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(DomainRelease))]
[JsonSerializable(typeof(DetachFunction))]
internal sealed partial class DomainJsonContext : JsonSerializerContext;

/// <summary>
/// <c>sites.domains.check</c> (AC-6): every five minutes, one run at a time, takes the due rows across projects through
/// <c>sites.due_domains</c> (verified first, then pending) and checks each in its own project as the <c>system</c> actor.
/// </summary>
internal sealed partial class DomainCheckJob(NpgsqlDataSource database, DomainChecks checks, DomainRoutes routes, IProjectDirectory projects,
    IOptions<SitesOptions> options, TimeProvider time, ILogger<DomainCheckJob> logger) : IJobHandler<NoPayload>
{
    private const string LockKey = "orvano.sites.domains.check";

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await using var lockConnection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var take = SitesSql.Command("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", lockConnection, null, SitesSql.Text(LockKey)))
        {
            if (!(bool)(await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false))
            {
                return;
            }
        }

        try
        {
            await RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await using var release = SitesSql.Command("SELECT pg_advisory_unlock(hashtextextended($1, 0))", lockConnection, null, SitesSql.Text(LockKey));
            await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var due = new List<(DomainId Id, ProjectId ProjectId)>();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = SitesSql.Command("SELECT id, project_id FROM sites.due_domains($1)", connection, null, SitesSql.Int(options.Value.Domains.ChecksPerRun)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                due.Add((DomainId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1))));
            }
        }

        var changed = false;
        foreach (var (id, projectId) in due)
        {
            changed |= await CheckOneAsync(id, projectId, cancellationToken).ConfigureAwait(false);
        }

        if (changed)
        {
            await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        if (due.Count > 0)
        {
            LogChecked(logger, due.Count);
        }
    }

    private async Task<bool> CheckOneAsync(DomainId id, ProjectId projectId, CancellationToken cancellationToken)
    {
        var project = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return false;
        }

        var row = await DomainJobsSql.ReadAsync(database, projectId, id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        var answer = await checks.LookAsync(row, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var locked = await DomainStore.FindByIdAsync(connection, transaction, projectId, id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);

        // A verify on another request checked it meanwhile: it is no longer due, or this lookup is the older one.
        if (locked is null || locked.NextCheckAt is not { } next || next > now || locked.Token != row.Token || locked.CheckedAt != row.CheckedAt)
        {
            return false;
        }

        var step = await checks.ApplyAsync(connection, transaction, locked, answer, project.OrganizationId, DomainChecks.ByJob, now, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return step.Event is not null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Checked {Count} custom domains")]
    private static partial void LogChecked(ILogger logger, int count);
}

/// <summary>
/// <c>sites.domains.release</c> (AC-6): runs in the verified holder's project as <c>system</c>. When the holder's record is
/// definitely gone, the holder goes back to pending with no grace (<c>claimed_elsewhere</c>) and the claimant is made due,
/// so the next check run verifies it in its own project. Anything else changes nothing.
/// </summary>
internal sealed class DomainReleaseJob(NpgsqlDataSource database, DomainChecks checks, DomainRoutes routes, IProjectDirectory projects,
    IOptions<SitesOptions> options, TimeProvider time) : IJobHandler<DomainRelease>
{
    public async Task HandleAsync(JobContext<DomainRelease> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        var row = await DomainJobsSql.ReadAsync(database, payload.HolderProjectId, payload.HolderId, cancellationToken).ConfigureAwait(false);
        if (row is not { IsVerified: true })
        {
            return;
        }

        if (await checks.LookAsync(row, cancellationToken).ConfigureAwait(false) != DnsAnswer.Missing)
        {
            return;
        }

        var now = time.GetUtcNow();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await projects.HoldAsync(connection, transaction, payload.HolderProjectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await SitesSql.UseProjectAsync(connection, transaction, payload.HolderProjectId, cancellationToken).ConfigureAwait(false);
            var locked = await DomainStore.FindByIdAsync(connection, transaction, payload.HolderProjectId, payload.HolderId, cancellationToken, "FOR UPDATE")
                .ConfigureAwait(false);

            // A check that ended while this lookup ran is the newer one: the claimant may verify again.
            if (locked is not { IsVerified: true } || locked.Token != row.Token || locked.CheckedAt != row.CheckedAt)
            {
                return;
            }

            var step = DomainCheckRules.Unverify(locked with { CheckedAt = now, CheckResult = CheckResults.RecordMissing }, now, options.Value.Domains,
                UnverifiedReasons.ClaimedElsewhere);
            await DomainStore.SetCheckAsync(connection, transaction, step.After, cancellationToken).ConfigureAwait(false);
            await checks.WriteEventAsync(connection, transaction, step.Event!, job.OrganizationId, locked, step.After, step.Reason, now, cancellationToken)
                .ConfigureAwait(false);
            await using (var due = SitesSql.Command("SELECT sites.make_due($1)", connection, transaction, SitesSql.Uuid(payload.ClaimantId.Value)))
            {
                await due.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The <c>sites_functions</c> consumer (AC-12): a deleted function's domains are detached by a job.</summary>
internal sealed class SitesFunctionsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "sites_functions";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [FunctionDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != FunctionDeleted.Type || recorded.Event.ProjectId is not { } projectId)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.FunctionDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no function.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, DomainJobs.DetachFunction, new DetachFunction(projectId, deleted.FunctionId),
                new EnqueueOptions
                {
                    DedupeKey = $"sites.detach_function:{deleted.FunctionId}",
                    OrganizationId = recorded.Event.OrganizationId,
                    ProjectId = projectId,
                },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>sites.detach_function</c> (AC-12): detaches the project's domains of a deleted function as <c>system</c>, each with
/// its <c>domain.updated</c> event and audit row. The daily sweep calls the same step for a function target that dangles.
/// </summary>
internal sealed class DetachFunctionJob(NpgsqlDataSource database, DomainDetach detach, IProjectDirectory projects) : IJobHandler<DetachFunction>
{
    public async Task HandleAsync(JobContext<DetachFunction> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await SitesSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        var rows = await DomainStore.OfFunctionAsync(connection, transaction, payload.ProjectId, payload.FunctionId, cancellationToken).ConfigureAwait(false);
        await detach.DetachAsync(connection, transaction, rows, job.OrganizationId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count > 0)
        {
            await detach.AfterCommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Reads one domain row under its project's wall, outside any lock, for a check's lookup.</summary>
internal static class DomainJobsSql
{
    public static async Task<DomainRow?> ReadAsync(NpgsqlDataSource database, ProjectId projectId, DomainId id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var row = await DomainStore.FindByIdAsync(connection, transaction, projectId, id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }
}
