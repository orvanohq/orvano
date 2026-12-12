using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens.Ending;

/// <summary>The payload of <c>ai.revoke_issuer_tokens</c>.</summary>
/// <param name="AccountId">The issuer whose access ended.</param>
/// <param name="Reason">The <c>revoked_reason</c> to write: one of the <c>issuer_*</c> reasons.</param>
/// <param name="Before">The event's <c>occurred_at</c>: only tokens created at or before it are revoked.</param>
internal sealed record RevokeIssuerTokens(AccountId AccountId, string Reason, DateTimeOffset Before);

/// <summary>The payload of <c>ai.forget_project</c>.</summary>
/// <param name="ProjectId">The deleted project.</param>
internal sealed record AiProjectRef(ProjectId ProjectId);

/// <summary>The JSON metadata of the Ai module's job payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RevokeIssuerTokens))]
[JsonSerializable(typeof(AiProjectRef))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class AiJsonContext : JsonSerializerContext;

/// <summary>The Ai module's job kinds (spec 0033, AC-18, AC-19, AC-21).</summary>
internal static class AiJobs
{
    /// <summary>Daily at 03:50 UTC.</summary>
    public const string TrimCron = "50 3 * * *";

    public static readonly JobDefinition<RevokeIssuerTokens> RevokeIssuerTokens =
        new("ai.revoke_issuer_tokens", AiJsonContext.Default.RevokeIssuerTokens, new JobOptions());

    public static readonly JobDefinition<AiProjectRef> ForgetProject =
        new("ai.forget_project", AiJsonContext.Default.AiProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> TrimAgentTokens =
        new("ai.agent_tokens.trim", AiJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>ai_issuers</c> (spec 0033, AC-18): when a person's access ends (sign out everywhere, a password change or reset,
/// the account deleted, or removed from the organization) queues <c>ai.revoke_issuer_tokens</c> in the consumer's
/// transaction, one job per event.
/// </summary>
internal sealed class AiIssuersConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "ai_issuers";

    public IReadOnlyCollection<EventDefinition>? Types { get; } =
        [AccountSignedOut.Definition, AccountPasswordChanged.Definition, AccountPasswordReset.Definition, AccountDeleted.Definition, MemberRemoved.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            var envelope = recorded.Event;
            (AccountId Account, string Reason)? ended = envelope.Type switch
            {
                AccountSignedOut.Type when Payload(envelope, OrvanoJsonContext.Default.AccountSignedOut) is { All: true } signedOut =>
                    (signedOut.AccountId, AgentTokenRevokeReasons.IssuerSignedOut),
                AccountPasswordChanged.Type => (Payload(envelope, OrvanoJsonContext.Default.AccountPasswordChanged).AccountId, AgentTokenRevokeReasons.IssuerPasswordChanged),
                AccountPasswordReset.Type => (Payload(envelope, OrvanoJsonContext.Default.AccountPasswordReset).AccountId, AgentTokenRevokeReasons.IssuerPasswordReset),
                AccountDeleted.Type => (Payload(envelope, OrvanoJsonContext.Default.AccountDeleted).AccountId, AgentTokenRevokeReasons.IssuerDeleted),
                MemberRemoved.Type => (Payload(envelope, OrvanoJsonContext.Default.MemberRemoved).AccountId, AgentTokenRevokeReasons.IssuerRemoved),
                _ => null,
            };
            if (ended is not { } issuer)
            {
                continue;
            }

            await queue.EnqueueAsync(context.Connection, context.Transaction, AiJobs.RevokeIssuerTokens,
                new RevokeIssuerTokens(issuer.Account, issuer.Reason, envelope.OccurredAt),
                new EnqueueOptions { DedupeKey = $"ai.revoke_issuer_tokens:{envelope.Id}" },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static T Payload<T>(EventEnvelope envelope, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        envelope.Payload.Deserialize(type) ?? throw new InvalidOperationException($"The event {envelope.Id} has no {envelope.Type} payload.");
}

/// <summary>
/// <c>ai.revoke_issuer_tokens</c> (spec 0033, AC-18): revokes every live token the account authorized at or before the
/// event, project by project. From spec 0063 (AC-18) it first marks used every unused OAuth code the account approved
/// by then, each project in its own transaction under its wall; that update waits for an exchange holding the code, so
/// the token step after it (a later statement, at <c>READ COMMITTED</c>) sees any token that exchange issued. Each
/// project is held first (a project being deleted is skipped; its tokens go with it), then, in one transaction under
/// its wall, each token still live is revoked with <c>agent_token.revoked</c> and its audit row, actor <c>system</c>.
/// Running it twice writes nothing the second time. This folder is the only place that names
/// <c>ai.find_issuer_tokens</c> and <c>ai.find_issuer_codes</c> (<c>AgentTokenFunctionAllowListTests</c>,
/// <c>OAuthFunctionAllowListTests</c>).
/// </summary>
internal sealed partial class RevokeIssuerTokensJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<RevokeIssuerTokensJob> logger) : IJobHandler<RevokeIssuerTokens>
{
    private const string FindSql = "SELECT id, project_id, organization_id, authorized_at FROM ai.find_issuer_tokens($1)";

    private const string FindCodesSql = "SELECT DISTINCT project_id FROM ai.find_issuer_codes($1) WHERE decided_at <= $2";

    private const string BurnCodesSql = "UPDATE ai.oauth_codes SET used_at = $3 WHERE issued_by = $1 AND used_at IS NULL AND decided_at <= $2";

    private const string LockSql = """
        SELECT id, name FROM ai.agent_tokens
        WHERE issued_by = $1 AND revoked_at IS NULL AND authorized_at <= $2
        ORDER BY id FOR NO KEY UPDATE
        """;

    private const string RevokeSql = "UPDATE ai.agent_tokens SET revoked_at = $1, revoked_reason = $2, updated_at = $1 WHERE id = ANY($3)";

    public async Task HandleAsync(JobContext<RevokeIssuerTokens> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (accountId, reason, before) = job.Payload;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await BurnCodesAsync(connection, accountId, before, cancellationToken).ConfigureAwait(false);

        var byProject = new Dictionary<ProjectId, OrganizationId>();
        await using (var find = new NpgsqlCommand(FindSql, connection))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.GetFieldValue<DateTimeOffset>(3) <= before)
                {
                    byProject[ProjectId.From(reader.GetGuid(1))] = OrganizationId.From(reader.GetGuid(2));
                }
            }
        }

        var revoked = 0;
        foreach (var (projectId, organizationId) in byProject)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                // Being deleted: ai.forget_project removes its tokens.
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            await AiSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var live = new List<(AgentTokenId Id, string Name)>();
            await using (var select = new NpgsqlCommand(LockSql, connection, transaction))
            {
                select.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                select.Parameters.Add(new NpgsqlParameter { Value = before, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    live.Add((AgentTokenId.From(reader.GetGuid(0)), reader.GetString(1)));
                }
            }

            if (live.Count == 0)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var now = time.GetUtcNow();
            await using (var update = new NpgsqlCommand(RevokeSql, connection, transaction))
            {
                update.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                update.Parameters.Add(new NpgsqlParameter { Value = reason, NpgsqlDbType = NpgsqlDbType.Text });
                update.Parameters.Add(new NpgsqlParameter { Value = live.Select(t => t.Id.Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var (id, name) in live)
            {
                await AgentTokenEndpoints.WriteRevokedAsync(outbox, audit, connection, transaction, id, projectId, name, reason, organizationId, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            revoked += live.Count;
        }

        metrics.Revoked(reason, revoked);
        LogRevoked(logger, revoked, accountId, reason);
    }

    // Spec 0063, AC-18: no code the account approved by then may still turn into a token. Each project's update runs in
    // its own committed transaction before the token step reads anything.
    private async Task BurnCodesAsync(NpgsqlConnection connection, AccountId accountId, DateTimeOffset before, CancellationToken cancellationToken)
    {
        var projectIds = new List<ProjectId>();
        await using (var find = new NpgsqlCommand(FindCodesSql, connection))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            find.Parameters.Add(new NpgsqlParameter { Value = before, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                projectIds.Add(ProjectId.From(reader.GetGuid(0)));
            }
        }

        foreach (var projectId in projectIds)
        {
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            await AiSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var burn = new NpgsqlCommand(BurnCodesSql, connection, transaction))
            {
                burn.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                burn.Parameters.Add(new NpgsqlParameter { Value = before, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                burn.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
                await burn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Revoked {Count} agent tokens issued by {AccountId} ({Reason})")]
    private static partial void LogRevoked(ILogger logger, int count, AccountId accountId, string reason);
}

/// <summary>
/// <c>ai_projects</c> (spec 0033, AC-19): queues <c>ai.forget_project</c> when <c>project.deleted</c> arrives, in the
/// consumer's transaction. One job per project, by dedupe key.
/// </summary>
internal sealed class AiProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "ai_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, AiJobs.ForgetProject, new AiProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"ai.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>ai.forget_project</c> (spec 0033, AC-19): deletes a deleted project's agent tokens, from spec 0061 its
/// approvals and from spec 0063 its OAuth codes, in one transaction under its wall. No event. It does not hold the project: it is already gone.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<AiProjectRef>
{
    public async Task HandleAsync(JobContext<AiProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AiSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        int deleted;
        await using (var delete = new NpgsqlCommand("DELETE FROM ai.agent_tokens WHERE project_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Spec 0063, AC-21: the project's OAuth codes go with it.
        await using (var delete = new NpgsqlCommand("DELETE FROM ai.oauth_codes WHERE project_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Spec 0061, AC-16: the project's approvals go with it.
        int approvals;
        await using (var delete = new NpgsqlCommand("DELETE FROM ai.approvals WHERE project_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            approvals = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, deleted, approvals);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Count} agent tokens, {Approvals} approvals")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, int count, int approvals);
}

/// <summary>
/// <c>ai.agent_tokens.trim</c> (spec 0033, AC-21): daily, for each project under its wall, deletes tokens that ended
/// (revoked or expired) more than <c>Ai:AgentTokens:KeepEnded</c> ago. No event: a named exception to the outbox rule.
/// </summary>
internal sealed partial class TrimAgentTokensJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<AiOptions> options,
    TimeProvider time,
    ILogger<TrimAgentTokensJob> logger) : IJobHandler<NoPayload>
{
    private const string TrimSql = "DELETE FROM ai.agent_tokens WHERE coalesce(revoked_at, expires_at) < $1";

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutOff = time.GetUtcNow() - options.Value.AgentTokens.KeepEnded;
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await AiSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            await using (var delete = new NpgsqlCommand(TrimSql, connection, transaction))
            {
                delete.Parameters.Add(new NpgsqlParameter { Value = cutOff, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                trimmed += await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LogTrimmed(logger, trimmed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} agent tokens that ended long ago")]
    private static partial void LogTrimmed(ILogger logger, int count);
}

/// <summary>Raw SQL helpers of the Ai module.</summary>
internal static class AiSql
{
    /// <summary>Sets the project wall for the rest of the transaction.</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction);
        wall.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
