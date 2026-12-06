using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>How to rotate the project's signing key.</summary>
internal sealed class RotateSigningKeyRequest
{
    /// <summary>
    /// Delete every other key at once instead of letting the old current key retire after about 20 minutes. Every access
    /// token they signed stops working until its app refreshes it; refresh tokens keep working. Use it when a key leaked.
    /// </summary>
    public bool RevokePrevious { get; init; }
}

/// <summary>One of the project's signing keys. Never its private half.</summary>
/// <param name="Id">The key; starts with <c>sgk_</c> and is the <c>kid</c> of the tokens it signs.</param>
/// <param name="Algorithm">Always <c>ES256</c>.</param>
/// <param name="Status"><c>current</c> (signs new tokens) or <c>retiring</c> (still verifies until <paramref name="RetiresAt"/>).</param>
/// <param name="PublicJwk">The public key as a JWK, as the JWKS endpoint serves it.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="RetiresAt">When it stops verifying tokens, or <see langword="null"/> while it is current.</param>
internal sealed record SigningKeyBody(SigningKeyId Id, string Algorithm, string Status, PublicJwk PublicJwk, DateTimeOffset CreatedAt, DateTimeOffset? RetiresAt)
{
    public static SigningKeyBody From(SigningKeyId id, string algorithm, string publicJwk, DateTimeOffset createdAt, DateTimeOffset? retiresAt, DateTimeOffset now) =>
        new(id, algorithm, SigningKey.StatusOf(retiresAt, now) ?? "retired", PublicJwk.Parse(publicJwk), createdAt, retiresAt);
}

/// <summary>
/// The signing key endpoints (spec 0016, "API surface"): <c>/v1/signing_keys</c>, management, in the project in
/// <c>Orvano-Project</c>. Reads are for any member; rotate and revoke for a developer or admin. Every change takes the
/// project hold and then the project's signing key lock, so changes of one project take turns.
/// </summary>
internal static partial class SigningKeyEndpoints
{
    private const string Columns = "id, algorithm, public_jwk::text, created_at, retires_at";

    public static void Map(RouteGroupBuilder keys)
    {
        keys.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("signing_key.list")
            .WithSummary("List the project's current and retiring signing keys, newest first. Public parts only.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        keys.MapPost("", RotateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("signing_key.rotate")
            .WithSummary("Make a new current signing key. The old one keeps verifying tokens for the access token lifetime plus 5 minutes, unless revoke_previous deletes it at once.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.SigningKeyLimitReached, AccessErrors.CsrfFailed);

        keys.MapGet("/{signing_key_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("signing_key.get")
            .WithSummary("Get one of the project's current or retiring signing keys.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.SigningKeyNotFound);

        keys.MapDelete("/{signing_key_id}", RevokeAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("signing_key.revoke")
            .WithSummary("Revoke a retiring signing key at once: tokens it signed are refused from the next request. The current key cannot be revoked; rotate instead.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.SigningKeyNotFound, AuthErrors.SigningKeyCurrent, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<Page<SigningKeyBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        ITenantContext tenant,
        NpgsqlDataSource database,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        Guid? before = null;
        if (page.AfterKeys(1) is { } after)
        {
            if (after[0].ValueKind != JsonValueKind.String || !SigningKeyId.TryParse(after[0].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = id.Value;
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var rows = new List<SigningKeyBody>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await using (var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM auth.signing_keys
            WHERE project_id = $1 AND (retires_at IS NULL OR retires_at > $2) AND ($3::uuid IS NULL OR id < $3::uuid)
            ORDER BY id DESC LIMIT $4
            """, connection, transaction))
        {
            command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
            command.Parameters.Add(UserSessionRows.Time(now));
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)before ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = page.Limit + 1, NpgsqlDbType = NpgsqlDbType.Integer });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(Read(reader, now));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage(rows, k => [k.Id.ToString()]));
    }

    private static async Task<Results<Ok<SigningKeyBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "signing_key_id")] SigningKeyId signingKeyId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var key = await ReadOneAsync(connection, transaction, signingKeyId, now, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return key is null || key.Status == "retired" ? NotFound(signingKeyId) : TypedResults.Ok(key);
    }

    private static async Task<Results<Created<SigningKeyBody>, ProblemResult>> RotateAsync(
        RotateSigningKeyRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        SigningKeyStore store,
        PublicKeyCache publicKeys,
        SigningKeySigner signer,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<SigningKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var revokePrevious = request.RevokePrevious;
        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await SigningKeyStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var live = await ReadLiveAsync(connection, transaction, projectId, now, cancellationToken).ConfigureAwait(false);
        if (revokePrevious)
        {
            foreach (var old in live)
            {
                await DeleteAsync(connection, transaction, old.Id, cancellationToken).ConfigureAwait(false);
                await WriteRevokedAsync(outbox, audit, connection, transaction, organizationId, projectId, old, now, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            if (live.Count >= SigningKey.MaxLiveKeys)
            {
                return AuthErrors.SigningKeyLimitReached.Problem($"The project already holds {SigningKey.MaxLiveKeys} signing keys that are current or retiring.");
            }

            if (live.FirstOrDefault(k => k.RetiresAt is null) is { } current)
            {
                var retiresAt = now + options.Value.UserSessions.AccessTokenLifetime + SigningKey.Overlap;
                await using (var update = new NpgsqlCommand("UPDATE auth.signing_keys SET retires_at = $2 WHERE id = $1", connection, transaction))
                {
                    update.Parameters.Add(SigningKeyJobs.Uuid(current.Id.Value));
                    update.Parameters.Add(UserSessionRows.Time(retiresAt));
                    await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await outbox.WriteAsync(connection, transaction, SigningKeySuperseded.Definition, organizationId, projectId, null,
                    new SigningKeySuperseded(current.Id, projectId, retiresAt), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, transaction, new AuditEntry(SigningKeySuperseded.Type, "signing_key", current.Id.ToString(),
                    AuditDiff.Of([("retires_at", null)], [("retires_at", retiresAt)]), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            }
        }

        var key = await store.MakeAsync(projectId, now, cancellationToken).ConfigureAwait(false);
        await store.InsertAsync(connection, transaction, projectId, organizationId, key, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            publicKeys.Forget(projectId);
            signer.Forget(projectId);
            metrics.SigningKeyRotated(revokePrevious);
            LogRotated(logger, key.Id, projectId, revokePrevious);
        }

        return ApiResults.Created($"/v1/signing_keys/{key.Id}", SigningKeyBody.From(key.Id, SigningKey.Es256, key.PublicJwk, now, null, now));
    }

    private static async Task<Results<NoContent, ProblemResult>> RevokeAsync(
        [FromRoute(Name = "signing_key_id")] SigningKeyId signingKeyId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        PublicKeyCache publicKeys,
        SigningKeySigner signer,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<SigningKeyEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await SigningKeyStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var key = await ReadOneAsync(connection, transaction, signingKeyId, now, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (key is null || key.Status == "retired")
        {
            return NotFound(signingKeyId);
        }

        if (key.RetiresAt is null)
        {
            return AuthErrors.SigningKeyCurrent.Problem($"The signing key {signingKeyId} is the project's current key.");
        }

        await DeleteAsync(connection, transaction, key.Id, cancellationToken).ConfigureAwait(false);
        await WriteRevokedAsync(outbox, audit, connection, transaction, organizationId, projectId, key, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            publicKeys.Forget(projectId);
            signer.Forget(projectId);
            LogRevoked(logger, key.Id, projectId);
        }

        return ApiResults.NoContent();
    }

    private static async Task<List<SigningKeyBody>> ReadLiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.signing_keys WHERE project_id = $1 AND (retires_at IS NULL OR retires_at > $2) ORDER BY id FOR UPDATE", connection, transaction);
        command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
        command.Parameters.Add(UserSessionRows.Time(now));
        var keys = new List<SigningKeyBody>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(Read(reader, now));
        }

        return keys;
    }

    private static async Task<SigningKeyBody?> ReadOneAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SigningKeyId id, DateTimeOffset now, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.signing_keys WHERE id = $1" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
        command.Parameters.Add(SigningKeyJobs.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader, now) : null;
    }

    private static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SigningKeyId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.signing_keys WHERE id = $1", connection, transaction);
        command.Parameters.Add(SigningKeyJobs.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteRevokedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, ProjectId projectId, SigningKeyBody key, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, transaction, SigningKeyRevoked.Definition, organizationId, projectId, null,
            new SigningKeyRevoked(key.Id, projectId), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SigningKeyRevoked.Type, "signing_key", key.Id.ToString(),
            SigningKeyJobs.Diff("before", key.Algorithm, key.Id), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
    }

    private static SigningKeyBody Read(NpgsqlDataReader reader, DateTimeOffset now) =>
        SigningKeyBody.From(SigningKeyId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), now);

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    private static ProblemResult NotFound(SigningKeyId id) => AuthErrors.SigningKeyNotFound.Problem($"The project has no current or retiring signing key with the ID {id}.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Rotated to the signing key {SigningKeyId} in the project {ProjectId} (revoke previous: {RevokePrevious})")]
    private static partial void LogRotated(ILogger logger, SigningKeyId signingKeyId, ProjectId projectId, bool revokePrevious);

    [LoggerMessage(Level = LogLevel.Information, Message = "Revoked the signing key {SigningKeyId} in the project {ProjectId}")]
    private static partial void LogRevoked(ILogger logger, SigningKeyId signingKeyId, ProjectId projectId);
}

/// <summary>The log category of the signing key endpoints.</summary>
internal sealed class SigningKeyEndpointsLog;
