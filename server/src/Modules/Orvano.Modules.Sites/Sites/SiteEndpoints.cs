using System.ComponentModel.DataAnnotations;
using System.Text.Json;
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
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Sites;

/// <summary>A new site.</summary>
internal sealed class CreateSiteRequest
{
    /// <summary>
    /// 1 to 30 lowercase letters, digits and single hyphens, a letter or digit at each end. It is the site's host label, so it
    /// is unique on the whole instance and never changes.
    /// </summary>
    [Required]
    public string? Name { get; init; }

    /// <summary>The variables pages read at the production address. Default empty. Values are public: never put a secret here.</summary>
    public SiteEnvVars? EnvProduction { get; init; }

    /// <summary>The variables pages read at every preview address. Default empty. Values are public: never put a secret here.</summary>
    public SiteEnvVars? EnvPreview { get; init; }

    /// <summary><c>static</c> (the default) to serve uploaded files, or <c>nextjs</c> to build an uploaded Next.js source and render it on the server.</summary>
    public string? Framework { get; init; }
}

/// <summary>A change to a site's environments. Each given environment replaces that environment's whole map.</summary>
internal sealed class UpdateSiteRequest
{
    /// <summary>The whole new production environment; <c>{}</c> empties it.</summary>
    public Optional<SiteEnvVars?> EnvProduction { get; init; }

    /// <summary>The whole new preview environment; <c>{}</c> empties it.</summary>
    public Optional<SiteEnvVars?> EnvPreview { get; init; }

    /// <summary><c>static</c> or <c>nextjs</c>: how the site's next uploads are treated. Deployments made before keep their own kind.</summary>
    public Optional<string?> Framework { get; init; }
}

/// <summary>The <c>/v1/sites</c> endpoints (spec 0076, AC-2, AC-3 and AC-8), all <c>management</c> in the caller's project.</summary>
internal static class SiteEndpoints
{
    public static void Map(RouteGroupBuilder sites)
    {
        sites.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site.create")
            .WithSummary("Create a site with a name, its host label, its framework (static files or a Next.js app rendered on the server), and optional production and preview environment variables. It serves nothing until a deployment is promoted.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.NameTaken, SitesErrors.NameReserved, SitesErrors.LimitReached,
                SitesErrors.EnvInvalid, AccessErrors.CsrfFailed);

        sites.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site.list")
            .WithSummary("List the project's sites, ordered by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        sites.MapGet("/{site}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site.get")
            .WithSummary("Get one of the project's sites by name, with its production deployment and environment variables.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound);

        sites.MapPatch("/{site}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site.update")
            .WithSummary("Replace a site's production or preview environment variables, or change its framework. Pages read the new values within seconds, with no new deployment; a new framework applies to the next upload.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.EnvInvalid, AccessErrors.CsrfFailed);

        sites.MapDelete("/{site}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site.delete")
            .WithSummary("Delete a site with every deployment it has. Its addresses stop answering at once, and its name is free for any project.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, AccessErrors.CsrfFailed);

        sites.MapPost("/{site}/rollback", RollbackAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site.rollback")
            .WithSummary("Point the site's production address back at its previous deployment, at once. A second rollback undoes the first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.NoPreviousDeployment,
                AccessErrors.CsrfFailed);
    }

    public static ProblemResult NotFound(string name) => SitesErrors.SiteNotFound.Problem($"The project has no site named '{name}'.");

    private static ProblemResult FrameworkInvalid() =>
        PlatformErrors.ValidationFailed.Problem(new FieldError("body", "framework", "invalid_value", "framework is static or nextjs."));

    /// <summary>Checks a request's environments: type errors as <c>request.validation_failed</c>, rule breaks as <c>site.env_invalid</c>.</summary>
    private static ProblemResult? CheckEnv(SitesOptions options, out SortedDictionary<string, string>? production, out SortedDictionary<string, string>? preview,
        SiteEnvVars? productionVars, bool productionGiven, SiteEnvVars? previewVars, bool previewGiven)
    {
        var typeErrors = new List<FieldError>();
        production = SiteEnv.Parse(productionVars, "env_production", typeErrors);
        preview = SiteEnv.Parse(previewVars, "env_preview", typeErrors);
        if (productionGiven && productionVars is null)
        {
            typeErrors.Add(new FieldError("body", "env_production", "invalid_type", "env_production is a JSON object of strings; {} empties it."));
        }

        if (previewGiven && previewVars is null)
        {
            typeErrors.Add(new FieldError("body", "env_preview", "invalid_type", "env_preview is a JSON object of strings; {} empties it."));
        }

        if (typeErrors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. typeErrors]);
        }

        var broken = (production is null ? null : SiteEnv.Check(production, "env_production", options.Env))
            ?? (preview is null ? null : SiteEnv.Check(preview, "env_preview", options.Env));
        return broken is null ? null : SitesErrors.EnvInvalid.Problem(broken);
    }

    private static async Task<Results<Created<Site>, ProblemResult>> CreateAsync(
        CreateSiteRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        SiteAddresses addresses,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!SiteNames.IsValid(request.Name))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "name", "invalid_format",
                "name is 1 to 30 lowercase letters, digits and single hyphens, starting and ending with a letter or digit."));
        }

        if (CheckEnv(options.Value, out var production, out var preview, request.EnvProduction, false, request.EnvPreview, false) is { } envProblem)
        {
            return envProblem;
        }

        if (request.Framework is not null && SiteFrameworks.Find(request.Framework) is null)
        {
            return FrameworkInvalid();
        }

        var name = request.Name!;
        if (SiteNames.IsReserved(name))
        {
            return SitesErrors.NameReserved.Problem($"The name '{name}' is reserved for the instance's own services.");
        }

        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var site = new SiteRow(SiteId.New(), projectId, name, null, null, production ?? SiteEnv.Empty, preview ?? SiteEnv.Empty, now, now,
            request.Framework ?? SiteFrameworks.StaticName);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await SitesSql.LockCountAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var limit = options.Value.MaxPerProject;
        await using (var count = SitesSql.Command("SELECT count(*) FROM sites.sites WHERE project_id = $1", connection, raw, SitesSql.Uuid(projectId.Value)))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L) >= limit)
            {
                return SitesErrors.LimitReached.Problem($"The project already holds {limit} sites, the most this instance allows (Sites:MaxPerProject).");
            }
        }

        try
        {
            await using var savepoint = SitesSql.Command("SAVEPOINT site_insert", connection, raw);
            await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var insert = SitesSql.Command("""
                INSERT INTO sites.sites (id, project_id, name, env_production, env_preview, created_at, updated_at, framework)
                VALUES ($1, $2, $3, $4, $5, $6, $6, $7)
                """, connection, raw, SitesSql.Uuid(site.Id.Value), SitesSql.Uuid(projectId.Value), SitesSql.Text(name),
                SitesSql.Json(SiteEnv.ToJson(site.EnvProduction)), SitesSql.Json(SiteEnv.ToJson(site.EnvPreview)), SitesSql.Time(now), SitesSql.Text(site.Framework));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (SitesSql.IsUniqueViolation(exception, SitesDbContext.NameIndex))
        {
            return SitesErrors.NameTaken.Problem($"A site named '{name}' already exists on this instance.");
        }

        await outbox.WriteAsync(connection, raw, SiteChanged.Created, tenant.OrganizationId, projectId, null, site.Changed(), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(SiteChanged.CreatedType, "site", site.Id.ToString(), AuditDiff.Of(null, site.Fields()),
            tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/sites/{name}", site.ToWire(addresses.Base));
    }

    private static async Task<Ok<Page<Site>>> ListAsync(PageRequest page, SitesDbContext db, ITenantContext tenant, SiteAddresses addresses,
        CancellationToken cancellationToken)
    {
        string? afterName = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || keys[1].ValueKind != JsonValueKind.String
                || !SiteId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterName = keys[0].GetString();
            afterId = id.Value;
        }

        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var rows = await SiteStore.ListAsync(connection, raw, projectId, afterName, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(addresses.Base))], s => [s.Name, s.Id]));
    }

    private static async Task<Results<Ok<Site>, ProblemResult>> GetAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        SiteAddresses addresses,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return site is null ? NotFound(name) : TypedResults.Ok(site.ToWire(addresses.Base));
    }

    private static async Task<Results<Ok<Site>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "site")] string name,
        UpdateSiteRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        SiteAddresses addresses,
        RouteCache routes,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (CheckEnv(options.Value, out var production, out var preview, request.EnvProduction.Value, request.EnvProduction.HasValue, request.EnvPreview.Value,
            request.EnvPreview.HasValue) is { } envProblem)
        {
            return envProblem;
        }

        if (request.Framework.HasValue && SiteFrameworks.Find(request.Framework.Value) is null)
        {
            return FrameworkInvalid();
        }

        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return NotFound(name);
        }

        var updated = site with
        {
            EnvProduction = production ?? site.EnvProduction,
            EnvPreview = preview ?? site.EnvPreview,
            Framework = request.Framework.HasValue ? request.Framework.Value! : site.Framework,
        };
        if (SameEnv(updated.EnvProduction, site.EnvProduction) && SameEnv(updated.EnvPreview, site.EnvPreview) && updated.Framework == site.Framework)
        {
            // Nothing changes: no event, no audit row, and the answer is the site as it is.
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(site.ToWire(addresses.Base));
        }

        updated = updated with { UpdatedAt = now };
        await using (var update = SitesSql.Command("UPDATE sites.sites SET env_production = $2, env_preview = $3, updated_at = $4, framework = $5 WHERE id = $1",
            connection, raw, SitesSql.Uuid(site.Id.Value), SitesSql.Json(SiteEnv.ToJson(updated.EnvProduction)), SitesSql.Json(SiteEnv.ToJson(updated.EnvPreview)),
            SitesSql.Time(now), SitesSql.Text(updated.Framework)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, SiteChanged.Updated, tenant.OrganizationId, projectId, null, updated.Changed(), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(SiteChanged.UpdatedType, "site", site.Id.ToString(),
            AuditDiff.Of([.. site.Fields().Skip(1)], [.. updated.Fields().Skip(1)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(updated.ToWire(addresses.Base));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SiteFiles files,
        RouteCache routes,
        Domains.DomainDetach detach,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return NotFound(name);
        }

        // Spec 0083, AC-12: the site's domains are detached first, each with its event, by the deleting caller.
        var domains = await Domains.DomainStore.OfSiteAsync(connection, raw, projectId, site.Id, cancellationToken).ConfigureAwait(false);
        await detach.DetachAsync(connection, raw, domains, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);

        long deployments;
        await using (var count = SitesSql.Command("SELECT count(*) FROM sites.deployments WHERE site_id = $1", connection, raw, SitesSql.Uuid(site.Id.Value)))
        {
            deployments = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        // Spec 0082, AC-6: every image of the site's Next.js deployments goes, 30 seconds later so a build that lost the race goes too.
        var images = new List<SiteDeploymentId>();
        await using (var built = SitesSql.Command("SELECT id FROM sites.deployments WHERE site_id = $1 AND kind = 'nextjs'", connection, raw,
            SitesSql.Uuid(site.Id.Value)))
        await using (var reader = await built.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                images.Add(SiteDeploymentId.From(reader.GetGuid(0)));
            }
        }

        await using (var delete = SitesSql.Command("DELETE FROM sites.sites WHERE id = $1", connection, raw, SitesSql.Uuid(site.Id.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (images.Count > 0)
        {
            await queue.EnqueueAsync(connection, raw, SitesJobs.DeleteImages, new DeleteSiteImages(projectId, images),
                new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + SitesJobs.ImageRemovalDelay },
                cancellationToken).ConfigureAwait(false);
        }

        await queue.EnqueueAsync(connection, raw, SitesJobs.DeleteFiles, new DeleteSiteFiles(projectId, site.Id),
            new EnqueueOptions { DedupeKey = $"sites.delete_files:{site.Id}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, raw, SiteDeleted.Definition, tenant.OrganizationId, projectId, null, new SiteDeleted(site.Id, site.Name, deployments), now,
            cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(SiteDeleted.Type, "site", site.Id.ToString(),
            AuditDiff.Of([.. site.Fields(), .. site.Pointers(), ("deployments", deployments)], null), tenant.OrganizationId, projectId, now), cancellationToken)
            .ConfigureAwait(false);
        if (dryRun.Active)
        {
            dryRun.RecordFile(files.SiteFolder(projectId, site.Id), "delete");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
            if (domains.Count > 0)
            {
                await detach.AfterCommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<Site>, ProblemResult>> RollbackAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        SiteAddresses addresses,
        RouteCache routes,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return NotFound(name);
        }

        if (site.Previous is null)
        {
            return SitesErrors.NoPreviousDeployment.Problem($"The site '{name}' has no previous production deployment.");
        }

        var moved = site with { Production = site.Previous, Previous = site.Production, UpdatedAt = now };
        await MovePointersAsync(connection, raw, outbox, audit, tenant.OrganizationId, site, moved, SitePointersMoved.RolledBack, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(moved.ToWire(addresses.Base));
    }

    /// <summary>Writes a site's new pointers with the event and audit row of a promote or rollback, in the caller's transaction (AC-8).</summary>
    internal static async Task MovePointersAsync(NpgsqlConnection connection, NpgsqlTransaction raw, IOutboxWriter outbox, IAuditWriter audit, OrganizationId? organizationId,
        SiteRow before, SiteRow after, EventDefinition<SitePointersMoved> definition, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var update = SitesSql.Command("""
            UPDATE sites.sites SET production_deployment_id = $2, previous_production_deployment_id = $3, updated_at = $4 WHERE id = $1
            """, connection, raw, SitesSql.Uuid(before.Id.Value), SitesSql.UuidOrNull(after.Production?.Value), SitesSql.UuidOrNull(after.Previous?.Value),
            SitesSql.Time(now)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (after.Production is { } production)
        {
            // Spec 0087, AC-16: a deployment that was ever in production is never pruned. Set once, riding on this move's event.
            await using var promoted = SitesSql.Command("UPDATE sites.deployments SET promoted_at = $3 WHERE site_id = $1 AND id = $2 AND promoted_at IS NULL",
                connection, raw, SitesSql.Uuid(before.Id.Value), SitesSql.Uuid(production.Value), SitesSql.Time(now));
            await promoted.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, definition, organizationId, before.ProjectId, null, after.Moved(), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(definition.Type, "site", before.Id.ToString(), AuditDiff.Of(before.Pointers(), after.Pointers()),
            organizationId, before.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    private static bool SameEnv(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value == pair.Value);
}
