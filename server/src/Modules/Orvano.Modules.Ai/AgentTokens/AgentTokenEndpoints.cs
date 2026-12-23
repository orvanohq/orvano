using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Ai.AgentTokens;

/// <summary>
/// The agent token endpoints for people (spec 0033, "API surface"): <c>/v1/agent_tokens</c>, each acting in the project
/// the <c>Orvano-Project</c> header names, for the console, the CLI and the API. None carries an agent mark, so an agent
/// can never issue, list or revoke tokens here. Every read and write runs in an <see cref="AiDbContext"/> transaction, so
/// the project wall shows the project's own tokens only.
/// </summary>
internal static partial class AgentTokenEndpoints
{
    private const string Live = "live";
    private const string All = "all";

    public static void Map(RouteGroupBuilder tokens)
    {
        tokens.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithSecretResponse()
            .WithName("agent_token.create")
            .WithSummary("Issue an agent token bound to this project, with its scopes, a lifetime (8 hours unless given) and optionally dry run only. The answer holds the token, shown this once.")
            .WithErrors(AiErrors.AgentTokenLimitReached, AccessErrors.CsrfFailed);

        tokens.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("agent_token.list")
            .WithSummary("List the project's agent tokens, newest first: live ones only, or all of them with status=all.");

        tokens.MapGet("/{agent_token_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("agent_token.get")
            .WithSummary("Get one of the project's agent tokens, in any state. Never the token itself.")
            .WithErrors(AiErrors.AgentTokenNotFound);

        tokens.MapDelete("/{agent_token_id}", RevokeAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("agent_token.revoke")
            .WithSummary("Revoke an agent token: the agent's very next request is refused. The token stays in the list with status=all.")
            .WithErrors(AiErrors.AgentTokenNotFound, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Created<NewAgentTokenBody>, ProblemResult>> CreateAsync(
        CreateAgentTokenRequest request,
        AiDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.AgentTokens)] RejectionLimiter limiter,
        IOptions<AiOptions> options,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentTokenEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (tenant.Actor is not { Type: ActorType.Account, Id: { } accountId })
        {
            return PlatformErrors.AuthForbidden.Problem("Only a person may issue an agent token.");
        }

        var projectId = ProjectOf(tenant);
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("An agent token create ran with no organization in the tenant context.");
        var settings = options.Value.AgentTokens;
        var now = time.GetUtcNow();
        var secret = AgentTokenSecret.Generate();
        var (token, errors) = AgentToken.Issue(projectId, organizationId, request.Name, request.Scopes, request.ExpiresInSeconds, request.DryRunOnly ?? false,
            AccountId.From(accountId), secret, settings.DefaultLifetime, settings.MaxLifetime, now);
        if (token is null)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors.Select(e => new FieldError("body", e.Field, e.Code, e.Reason))]);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // Creates in one project take turns, so the limit holds.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({"ai.agent_tokens:" + projectId.Value}))", cancellationToken).ConfigureAwait(false);
            var limit = settings.MaxLivePerProject;
            if (await db.AgentTokens.CountAsync(t => t.RevokedAt == null && t.ExpiresAt > now, cancellationToken).ConfigureAwait(false) >= limit)
            {
                return AiErrors.AgentTokenLimitReached.Problem($"The project already holds {limit} live agent tokens, the most this instance allows.",
                    $"Revoke tokens you no longer use. A project holds at most {limit} live agent tokens.");
            }

            db.AgentTokens.Add(token);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = Raw(db, transaction);
            await outbox.WriteAsync(connection, raw, AgentTokenCreated.Definition, organizationId, projectId, null,
                new AgentTokenCreated(token.Id, projectId, token.Name, token.Scopes, token.DryRunOnly, token.ExpiresAt, token.IssuedBy), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, CreatedAudit(token, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            limiter.Remember(secret.Hash);
            metrics.Created();
            LogCreated(logger, token.Id, projectId);
        }

        return ApiResults.Created($"/v1/agent_tokens/{token.Id}", NewAgentTokenBody.From(token, secret, tenant.Actor.Name, dryRun.Active, now));
    }

    private static async Task<Results<Ok<Page<AgentTokenBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        AiDbContext db,
        NpgsqlDataSource database,
        IAccountDirectory accounts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (status is not (null or Live or All))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "status", "invalid", "status is live (the default) or all."));
        }

        Guid? before = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String || !AgentTokenId.TryParse(keys[0].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = id.Value;
        }

        var all = status == All;
        var now = time.GetUtcNow();
        List<AgentToken> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await db.AgentTokens
                .FromSql($"""
                    SELECT * FROM ai.agent_tokens
                    WHERE ({before}::uuid IS NULL OR id < {before}::uuid)
                      AND ({all} OR (revoked_at IS NULL AND expires_at > {now}))
                    ORDER BY id DESC LIMIT {page.Limit + 1}
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var issuers = await AgentTokenBody.IssuersAsync(accounts, rows, cancellationToken).ConfigureAwait(false);
        var clients = await AgentTokenOAuthClientBody.ClientsAsync(database, rows, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(t => AgentTokenBody.From(t, issuers.GetValueOrDefault(t.IssuedBy)?.Name, clients, now))], t => [t.Id.ToString()]));
    }

    private static async Task<Results<Ok<AgentTokenBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "agent_token_id")] AgentTokenId agentTokenId,
        AiDbContext db,
        NpgsqlDataSource database,
        IAccountDirectory accounts,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var token = await db.AgentTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == agentTokenId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return NotFound(agentTokenId);
        }

        var issuer = await accounts.GetAsync(token.IssuedBy, cancellationToken).ConfigureAwait(false);
        var clients = await AgentTokenOAuthClientBody.ClientsAsync(database, [token], cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(AgentTokenBody.From(token, issuer?.Name, clients, time.GetUtcNow()));
    }

    private static Task<Results<NoContent, ProblemResult>> RevokeAsync(
        [FromRoute(Name = "agent_token_id")] AgentTokenId agentTokenId,
        AiDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentTokenEndpointsLog> logger,
        CancellationToken cancellationToken) =>
        RevokeOneAsync(agentTokenId, AgentTokenRevokeReasons.Person, db, tenant, outbox, audit, idempotency, dryRun, metrics, time, logger, cancellationToken);

    /// <summary>
    /// Revokes one token of the tenant's project for <paramref name="reason"/>: <c>204</c>, and nothing written when it
    /// was revoked already. Shared by the management revoke and the agent's own revoke.
    /// </summary>
    internal static async Task<Results<NoContent, ProblemResult>> RevokeOneAsync(
        AgentTokenId agentTokenId,
        string reason,
        AiDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentTokenEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = Raw(db, transaction);

            // An approval running this token's plan holds the row (spec 0101, AC-7).
            await LockWait.BoundAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            var rows = await db.AgentTokens.FromSql($"SELECT * FROM ai.agent_tokens WHERE id = {agentTokenId.Value} FOR NO KEY UPDATE")
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return NotFound(agentTokenId);
            }

            var token = rows[0];
            if (!token.Revoke(reason, now))
            {
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return ApiResults.NoContent();
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await WriteRevokedAsync(outbox, audit, connection, raw, token, tenant.OrganizationId, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(agentTokenId);
        }

        if (!dryRun.Active)
        {
            metrics.Revoked(reason);
            LogRevoked(logger, agentTokenId, projectId, reason);
        }

        return ApiResults.NoContent();
    }

    /// <summary>The audit row of <c>agent_token.created</c>, for the create and the OAuth exchange (spec 0063).</summary>
    internal static AuditEntry CreatedAudit(AgentToken token, DateTimeOffset now) =>
        new(AgentTokenCreated.EventType, "agent_token", token.Id.ToString(),
            AuditDiff.Of(null, [("name", token.Name), ("scopes", token.Scopes), ("dry_run_only", token.DryRunOnly), ("expires_at", token.ExpiresAt),
                ("secret_hint", token.SecretHint), ("issued_by", token.IssuedBy.ToString()), ("oauth_client_id", token.OAuthClientId?.ToString())]),
            token.OrganizationId, token.ProjectId, now);

    /// <summary>Writes <c>agent_token.revoked</c> and its audit row for a token just revoked, in the caller's transaction.</summary>
    internal static Task WriteRevokedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction raw,
        AgentToken token, OrganizationId? organizationId, DateTimeOffset now, CancellationToken cancellationToken) =>
        WriteRevokedAsync(outbox, audit, connection, raw, token.Id, token.ProjectId, token.Name,
            token.RevokedReason ?? throw new InvalidOperationException("The token is not revoked."), organizationId, now, cancellationToken);

    /// <summary>Writes <c>agent_token.revoked</c> and its audit row, in the caller's transaction.</summary>
    internal static async Task WriteRevokedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction raw,
        AgentTokenId tokenId, ProjectId projectId, string name, string reason, OrganizationId? organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, raw, AgentTokenRevoked.Definition, organizationId, projectId, null,
            new AgentTokenRevoked(tokenId, projectId, name, reason), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(AgentTokenRevoked.EventType, "agent_token", tokenId.ToString(),
            AuditDiff.Of([("revoked_at", null)], [("revoked_at", now), ("reason", reason)]), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The project the tenant context names: set by the Projects or agent stage before any marked endpoint runs.</summary>
    internal static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("An agent token endpoint ran with no project in the tenant context.");

    internal static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(AiDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    internal static ProblemResult NotFound(AgentTokenId agentTokenId) =>
        AiErrors.AgentTokenNotFound.Problem($"The project has no agent token with the ID {agentTokenId}.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Issued the agent token {AgentTokenId} in the project {ProjectId}")]
    private static partial void LogCreated(ILogger logger, AgentTokenId agentTokenId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Revoked the agent token {AgentTokenId} in the project {ProjectId} ({Reason})")]
    private static partial void LogRevoked(ILogger logger, AgentTokenId agentTokenId, ProjectId projectId, string reason);
}

/// <summary>The log category of the agent token endpoints.</summary>
internal sealed class AgentTokenEndpointsLog;
