using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Persistence;
using Orvano.Modules.Projects.Platforms;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Projects.ApiKeys;

/// <summary>
/// The key endpoints (spec 0013, "API surface"): <c>/v1/api_keys</c>, each acting in the project the
/// <c>Orvano-Project</c> header names, for people in the console, CLI and MCP. Every read and write runs in a
/// <see cref="ProjectsDbContext"/> transaction, so the project wall shows the project's own keys only. Lock order is
/// always the project row first, the key row second.
/// </summary>
internal static partial class ApiKeyEndpoints
{
    private const string Live = "live";
    private const string All = "all";

    public static void Map(RouteGroupBuilder keys)
    {
        keys.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithSecretResponse()
            .WithName("api_key.create")
            .WithSummary("Create a server key with a name, its scopes and an optional expiry. The answer holds its secret, shown this once.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.ApiKeyLimitReached, AccessErrors.CsrfFailed);

        keys.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("api_key.list")
            .WithSummary("List the project's keys, newest first: live ones only, or all of them with status=all.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound);

        keys.MapGet("/{api_key_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("api_key.get")
            .WithSummary("Get one of the project's keys, in any state. Never its secret.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.ApiKeyNotFound);

        keys.MapPatch("/{api_key_id}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("api_key.update")
            .WithSummary("Rename a key. Its scopes and expiry never change.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.ApiKeyNotFound, ProjectsErrors.ApiKeyNotLive, AccessErrors.CsrfFailed);

        keys.MapDelete("/{api_key_id}", RevokeAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("api_key.revoke")
            .WithSummary("Revoke a key: the very next request with it is refused. The key stays in the list with status=all.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.ApiKeyNotFound, AccessErrors.CsrfFailed);

        keys.MapPost("/{api_key_id}/roll", RollAsync)
            .RequiresRole(ApiRole.Developer)
            .WithSecretResponse()
            .WithName("api_key.roll")
            .WithSummary("Replace a key with a new one of the same name and scopes. The old key keeps working for the grace period. The answer holds the new secret, shown this once.")
            .WithErrors(ProjectsErrors.ProjectRequired, ProjectsErrors.ProjectNotFound, ProjectsErrors.ApiKeyNotFound, ProjectsErrors.ApiKeyNotLive,
                ProjectsErrors.ApiKeyAlreadyRolled, ProjectsErrors.ApiKeyLimitReached, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Created<NewApiKeyBody>, ProblemResult>> CreateAsync(
        CreateApiKeyRequest request,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.ApiKeys)] RejectionLimiter limiter,
        IOptions<ProjectsOptions> options,
        ProjectsMetrics metrics,
        TimeProvider time,
        ILogger<ApiKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var projectId = PlatformEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var secret = ApiKeySecret.Generate();
        var (key, errors) = ApiKey.Create(projectId, request.Name, request.Scopes, request.ExpiresAt, secret, now);
        if (key is null)
        {
            return Invalid(errors);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await LockProjectAsync(db, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectGone(projectId);
            }

            var limit = options.Value.MaxApiKeysPerProject;
            if (await CountLiveAsync(db, null, now, cancellationToken).ConfigureAwait(false) >= limit)
            {
                return LimitReached(limit);
            }

            db.ApiKeys.Add(key);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = PlatformEndpoints.Raw(db, transaction);
            await WriteCreatedAsync(outbox, audit, connection, raw, tenant, key, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            limiter.Remember(secret.Hash);
            metrics.ApiKeyCreated(rolled: false);
            LogCreated(logger, key.Id, projectId);
        }

        return ApiResults.Created($"/v1/api_keys/{key.Id}", NewApiKeyBody.From(key, secret, dryRun.Active, now));
    }

    private static async Task<Results<Ok<Page<ApiKeyBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        [FromQuery(Name = "status")] string? status,
        ProjectsDbContext db,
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
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String || !ApiKeyId.TryParse(keys[0].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = id.Value;
        }

        var all = status == All;
        var now = time.GetUtcNow();
        List<ApiKey> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await db.ApiKeys
                .FromSql($"""
                    SELECT * FROM projects.api_keys
                    WHERE ({before}::uuid IS NULL OR id < {before}::uuid)
                      AND ({all} OR (revoked_at IS NULL AND (expires_at IS NULL OR expires_at > {now})))
                    ORDER BY id DESC LIMIT {page.Limit + 1}
                    """)
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(page.ToPage([.. rows.Select(k => ApiKeyBody.From(k, now))], k => [k.Id.ToString()]));
    }

    private static async Task<Results<Ok<ApiKeyBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "api_key_id")] ApiKeyId apiKeyId,
        ProjectsDbContext db,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var key = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == apiKeyId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return key is null ? NotFound(apiKeyId) : TypedResults.Ok(ApiKeyBody.From(key, time.GetUtcNow()));
    }

    private static async Task<Results<Ok<ApiKeyBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "api_key_id")] ApiKeyId apiKeyId,
        UpdateApiKeyRequest request,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        TimeProvider time,
        ILogger<ApiKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        string? name = null;
        if (request.Name.HasValue)
        {
            if (request.Name.Value is null)
            {
                return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "name", "invalid_type", "A key needs a name; leave the field out to keep it."));
            }

            if (!DisplayName.TryCheck(request.Name.Value, "key", out var trimmed, out var code, out var reason))
            {
                return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "name", code, reason));
            }

            name = trimmed;
        }

        var projectId = PlatformEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        ApiKey key;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var found = await LockKeyAsync(db, apiKeyId, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return NotFound(apiKeyId);
            }

            key = found;
            if (key.StatusAt(now) != ApiKeyStatus.Live)
            {
                return NotLive(key);
            }

            var previous = key.Name;
            var (connection, raw) = PlatformEndpoints.Raw(db, transaction);
            if (name is null || !key.Rename(name, now))
            {
                // Nothing to change: nothing to write, and a retry with the same key answers the same.
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(ApiKeyBody.From(key, now));
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, ApiKeyRenamed.Definition, tenant.OrganizationId, projectId, null,
                new ApiKeyRenamed(key.Id, projectId, key.Name, previous), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(ApiKeyRenamed.EventType, "api_key", key.Id.ToString(),
                AuditDiff.Of([("name", previous)], [("name", key.Name)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(apiKeyId);
        }

        LogRenamed(logger, key.Id, projectId);
        return TypedResults.Ok(ApiKeyBody.From(key, now));
    }

    private static async Task<Results<NoContent, ProblemResult>> RevokeAsync(
        [FromRoute(Name = "api_key_id")] ApiKeyId apiKeyId,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        ProjectsMetrics metrics,
        TimeProvider time,
        ILogger<ApiKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var projectId = PlatformEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var key = await LockKeyAsync(db, apiKeyId, cancellationToken).ConfigureAwait(false);
            if (key is null)
            {
                return NotFound(apiKeyId);
            }

            var (connection, raw) = PlatformEndpoints.Raw(db, transaction);
            if (!key.Revoke(now))
            {
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return ApiResults.NoContent();
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, ApiKeyRevoked.Definition, tenant.OrganizationId, projectId, null,
                new ApiKeyRevoked(key.Id, projectId, key.Name), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(ApiKeyRevoked.EventType, "api_key", key.Id.ToString(),
                AuditDiff.Of([("revoked_at", null)], [("revoked_at", now)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(apiKeyId);
        }

        if (!dryRun.Active)
        {
            metrics.ApiKeyRevoked();
            LogRevoked(logger, apiKeyId, projectId);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Created<NewApiKeyBody>, ProblemResult>> RollAsync(
        [FromRoute(Name = "api_key_id")] ApiKeyId apiKeyId,
        RollApiKeyRequest request,
        ProjectsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.ApiKeys)] RejectionLimiter limiter,
        IOptions<ProjectsOptions> options,
        ProjectsMetrics metrics,
        TimeProvider time,
        ILogger<ApiKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var projectId = PlatformEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var grace = request.GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : options.Value.ApiKeys.DefaultRollGrace;
        var secret = ApiKeySecret.Generate();
        ApiKey successor;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await LockProjectAsync(db, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectGone(projectId);
            }

            var old = await LockKeyAsync(db, apiKeyId, cancellationToken).ConfigureAwait(false);
            if (old is null)
            {
                return NotFound(apiKeyId);
            }

            // Already rolled is checked first, so the loser of two rolls at once always gets this code.
            if (old.RolledToId is { } rolledTo)
            {
                return ProjectsErrors.ApiKeyAlreadyRolled.Problem($"The API key {old.Id} was already rolled to {rolledTo}.");
            }

            if (old.StatusAt(now) != ApiKeyStatus.Live)
            {
                return NotLive(old);
            }

            var limit = options.Value.MaxApiKeysPerProject;
            if (await CountLiveAsync(db, old.Id, now, cancellationToken).ConfigureAwait(false) >= limit)
            {
                return LimitReached(limit);
            }

            var oldExpiry = old.ExpiresAt;
            successor = old.Successor(secret, now);
            db.ApiKeys.Add(successor);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            old.RolledTo(successor.Id, now + grace, now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var (connection, raw) = PlatformEndpoints.Raw(db, transaction);
            await WriteCreatedAsync(outbox, audit, connection, raw, tenant, successor, old.Id, now, cancellationToken).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, ApiKeyRolled.Definition, tenant.OrganizationId, projectId, null,
                new ApiKeyRolled(old.Id, projectId, successor.Id, old.ExpiresAt!.Value), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(ApiKeyRolled.EventType, "api_key", old.Id.ToString(),
                AuditDiff.Of([("expires_at", oldExpiry)], [("expires_at", old.ExpiresAt), ("rolled_to_id", successor.Id.ToString())]),
                tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound(apiKeyId);
        }

        if (!dryRun.Active)
        {
            limiter.Remember(secret.Hash);
            metrics.ApiKeyCreated(rolled: true);
            LogRolled(logger, apiKeyId, successor.Id, projectId);
        }

        return ApiResults.Created($"/v1/api_keys/{successor.Id}", NewApiKeyBody.From(successor, secret, dryRun.Active, now));
    }

    /// <summary>Takes the project row lock: creates and rolls of one project take turns, so the limit holds.</summary>
    private static async Task<bool> LockProjectAsync(ProjectsDbContext db, ProjectId projectId, CancellationToken cancellationToken)
    {
        var held = await db.Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM projects.projects WHERE id = {projectId.Value} FOR NO KEY UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return held.Count > 0;
    }

    private static async Task<ApiKey?> LockKeyAsync(ProjectsDbContext db, ApiKeyId apiKeyId, CancellationToken cancellationToken)
    {
        var rows = await db.ApiKeys.FromSql($"SELECT * FROM projects.api_keys WHERE id = {apiKeyId.Value} FOR NO KEY UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>The project's live keys, leaving out <paramref name="except"/> (the key being rolled).</summary>
    private static Task<int> CountLiveAsync(ProjectsDbContext db, ApiKeyId? except, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.ApiKeys.CountAsync(k => k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now) && (except == null || k.Id != except), cancellationToken);

    private static async Task WriteCreatedAsync(IOutboxWriter outbox, IAuditWriter audit, Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction raw,
        ITenantContext tenant, ApiKey key, ApiKeyId? rolledFrom, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, raw, ApiKeyCreated.Definition, tenant.OrganizationId, key.ProjectId, null,
            new ApiKeyCreated(key.Id, key.ProjectId, key.Name, key.Scopes, key.ExpiresAt, rolledFrom), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(ApiKeyCreated.EventType, "api_key", key.Id.ToString(),
            AuditDiff.Of(null, [("name", key.Name), ("scopes", key.Scopes), ("expires_at", key.ExpiresAt), ("secret_hint", key.SecretHint)]),
            tenant.OrganizationId, key.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    private static ProblemResult Invalid(IReadOnlyList<ApiKeyFieldError> errors) =>
        PlatformErrors.ValidationFailed.Problem([.. errors.Select(e => new FieldError("body", e.Field, e.Code, e.Reason))]);

    private static ProblemResult NotFound(ApiKeyId apiKeyId) =>
        ProjectsErrors.ApiKeyNotFound.Problem($"The project has no API key with the ID {apiKeyId}.");

    private static ProblemResult NotLive(ApiKey key) =>
        ProjectsErrors.ApiKeyNotLive.Problem($"The API key {key.Id} is {(key.RevokedAt is null ? "expired" : "revoked")}.");

    private static ProblemResult LimitReached(int limit) =>
        ProjectsErrors.ApiKeyLimitReached.Problem($"The project already holds {limit} live API keys, the most this instance allows.",
            $"Revoke a key you no longer use. A project holds at most {limit} live keys.");

    private static ProblemResult ProjectGone(ProjectId projectId) =>
        ProjectsErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the API key {ApiKeyId} in the project {ProjectId}")]
    private static partial void LogCreated(ILogger logger, ApiKeyId apiKeyId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Renamed the API key {ApiKeyId} in the project {ProjectId}")]
    private static partial void LogRenamed(ILogger logger, ApiKeyId apiKeyId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Revoked the API key {ApiKeyId} in the project {ProjectId}")]
    private static partial void LogRevoked(ILogger logger, ApiKeyId apiKeyId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rolled the API key {ApiKeyId} to {SuccessorId} in the project {ProjectId}")]
    private static partial void LogRolled(ILogger logger, ApiKeyId apiKeyId, ApiKeyId successorId, ProjectId projectId);
}

/// <summary>The log category of the key endpoints.</summary>
internal sealed class ApiKeyEndpointsLog;
