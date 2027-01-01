using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Functions.Secrets;

/// <summary>A project secret to set: created when the name is new, else its value replaced.</summary>
internal sealed class SetSecretRequest
{
    /// <summary>The environment variable name every function of the project gets it as: ^[A-Za-z_][A-Za-z0-9_]{0,127}$, case sensitive, not reserved.</summary>
    [Required]
    public string? Name { get; init; }

    /// <summary>The value: text of 1 to 32768 UTF-8 bytes with no NUL. It is never answered back.</summary>
    [Required(AllowEmptyStrings = true)]
    public string? Value { get; init; }
}

/// <summary>The <c>/v1/secrets</c> endpoints (spec 0060, AC-7), all <c>management</c> in the caller's project.</summary>
internal static class SecretEndpoints
{
    private const string SetTool = """
        Set a project secret: every function of the project gets it as an environment variable named name, from its next call on. name is ^[A-Za-z_][A-Za-z0-9_]{0,127}$, case sensitive; PORT, HOME, PATH, HTTP_PROXY, HTTPS_PROXY, NO_PROXY and any name starting ORVANO_ are reserved. value is text of 1 to 32768 bytes with no NUL. Setting an existing name replaces its value, which cannot be undone. A project holds at most 50 secrets of at most 49152 bytes together. The answer never holds the value, and no tool can read it back.
        """;

    private const string ListTool = """
        List the project's secret names with when each was created and last set, by name, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Values are never shown.
        """;

    public static void Map(RouteGroupBuilder secrets)
    {
        secrets.MapPost("", SetAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("secret.set")
            .WithSummary("Set a project secret: create it, or replace its value. Every function of the project gets it as an environment variable from its next call.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.SecretNameReserved, FunctionsErrors.SecretLimitReached,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("set_secret", "Set a project secret", SetTool, destructive: true);

        secrets.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("secret.list")
            .WithSummary("List the project's secrets by name. Values are never answered.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_secrets", "List project secrets", ListTool);

        secrets.MapDelete("/{name}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("secret.delete")
            .WithSummary("Delete a project secret. The next function call no longer gets it.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.SecretNotFound, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<SecretInfo>, ProblemResult>> SetAsync(
        SetSecretRequest request,
        FunctionsDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        ISecretProtector protector,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        SealedSecretCache cache,
        CancellationToken cancellationToken)
    {
        // No problem here quotes the name's or the value's text: only the field and the bound.
        var errors = new List<FieldError>();
        if (!SecretName.IsValid(request.Name))
        {
            errors.Add(new FieldError("body", "name", "invalid_format", "name matches ^[A-Za-z_][A-Za-z0-9_]{0,127}$."));
        }

        var valueBytes = SecretName.ValueBytes(request.Value);
        if (valueBytes is null)
        {
            errors.Add(new FieldError("body", "value", "invalid_value", $"value is text of 1 to {SecretOptions.MaxValueBytes} UTF-8 bytes with no NUL character."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var name = request.Name!;
        if (SecretName.IsReserved(name))
        {
            return FunctionsErrors.SecretNameReserved.Problem(
                "The name is one the sandbox sets itself or starts with ORVANO_, in any case.", "Pick another name.");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);

        // Sealed before the transaction: the project's data key is made on first use in its own short transaction.
        var sealedValue = await protector.ProtectAsync(SecretScope.ForProject(projectId), SecretStore.Purpose, new SecretValue(request.Value!), name, cancellationToken)
            .ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await SecretStore.LockAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var existing = await SecretStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        var (count, bytes) = await SecretStore.TotalsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var nameBytes = Encoding.UTF8.GetByteCount(name);
        var max = options.Value.Secrets.MaxPerProject;
        if (existing is null && count >= max)
        {
            return FunctionsErrors.SecretLimitReached.Problem(
                $"The project already holds {count} secrets, the most this instance allows (Functions:Secrets:MaxPerProject is {max}).");
        }

        var after = bytes - (existing is { } old ? nameBytes + old.ValueBytes : 0) + nameBytes + valueBytes!.Value;
        if (after > SecretOptions.MaxTotalBytes)
        {
            return FunctionsErrors.SecretLimitReached.Problem(
                $"The project's secret names and values would take {after} bytes together, over the {SecretOptions.MaxTotalBytes} allowed.");
        }

        var row = new SecretRow(name, existing?.Row.CreatedAt ?? now, now);
        await using (var upsert = FunctionsSql.Command("""
            INSERT INTO functions.secrets (project_id, name, value, created_at, updated_at) VALUES ($1, $2, $3, $4, $4)
            ON CONFLICT (project_id, name) DO UPDATE SET value = EXCLUDED.value, updated_at = EXCLUDED.updated_at
            """, connection, raw, FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(name),
            new Npgsql.NpgsqlParameter { Value = sealedValue, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea }, FunctionsSql.Time(now)))
        {
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var definition = existing is null ? SecretChanged.Created : SecretChanged.Updated;
        await outbox.WriteAsync(connection, raw, definition, tenant.OrganizationId, projectId, null, new SecretChanged(name), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(definition.Type, "secret", name,
            AuditDiff.Of(existing is null ? null : [("name", name)], [("name", name)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        cache.Drop(projectId);
        return TypedResults.Ok(row.ToWire());
    }

    private static async Task<Ok<Page<SecretInfo>>> ListAsync(PageRequest page, FunctionsDbContext db, ITenantContext tenant, CancellationToken cancellationToken)
    {
        string? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String)
            {
                throw PageRequest.InvalidCursor();
            }

            after = keys[0].GetString();
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var rows = await SecretStore.ListAsync(connection, raw, projectId, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire())], s => [s.Name]));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "name")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        TimeProvider time,
        SealedSecretCache cache,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        if (!SecretName.IsValid(name))
        {
            return FunctionsErrors.SecretNotFound.Problem("The project has no secret with this name.");
        }

        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await SecretStore.LockAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        await using (var delete = FunctionsSql.Command("DELETE FROM functions.secrets WHERE project_id = $1 AND name = $2", connection, raw,
            FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(name)))
        {
            if (await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return FunctionsErrors.SecretNotFound.Problem($"The project has no secret named {name}.");
            }
        }

        await outbox.WriteAsync(connection, raw, SecretChanged.Deleted, tenant.OrganizationId, projectId, null, new SecretChanged(name), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(SecretChanged.DeletedType, "secret", name, AuditDiff.Of([("name", name)], null), tenant.OrganizationId,
            projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        cache.Drop(projectId);
        return ApiResults.NoContent();
    }
}
