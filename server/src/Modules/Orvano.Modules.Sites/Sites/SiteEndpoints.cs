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
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Builds;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Api;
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
    private const string ListTool = """
        List the project's sites, ordered by name, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Each shows its name (also its host label), framework (static or nextjs), url (the production address, null until a deployment is promoted or when the instance has no sites domain), production_deployment_id and previous_production_deployment_id. Environment variables show names only: every value is "" and env_withheld is true, since an agent never reads them. Use get_site for one site and list_site_deployments for its deployments.
        """;

    private const string GetTool = """
        Get one site by name: its framework, url (the production address), production_deployment_id, previous_production_deployment_id (what rollback_site returns to) and its environment variable names (every value is "" and env_withheld is true for an agent; people set values in the console). Then list_site_deployments, deploy_site, promote_site_deployment or rollback_site.
        """;

    private const string CreateTool = """
        Create a site: name (1 to 30 lowercase letters, digits and single hyphens, a letter or digit at each end; it is the site's host label, unique on the whole instance, and never changes) and framework (static, the default, for built files such as a Vite or Astro output folder; or nextjs for a Next.js app's source, built and rendered on the server). Leave env_production and env_preview out: an agent never sets environment values (site.env_people_only); a person sets them in the console. The site serves nothing until a deployment is promoted: follow with deploy_site (promote true serves it at once). Try it first with dry_run: true.
        """;

    private const string RollbackTool = """
        Point a site's production address back at its previous production deployment, at once (previous_production_deployment_id from get_site). A second rollback undoes the first. On a nextjs site this needs the admin scope, since its code runs with the project's secrets (else agent.approval_required). Answers the site with its new pointers.
        """;

    private const string DeleteTool = """
        Ask a person to delete a site with every deployment, its files and its GitHub link, for good; its custom domains are detached and its name becomes free for any project. Nothing is deleted now: the answer is pending_approval (its id, status and expires_at), and a member approves or rejects it in the console within 24 hours. Inputs: site (its name) and reason (optional, at most 500 characters, shown to the person). The person sees whether it is live, its domains and its GitHub link; if its production deployment changes, a domain is pointed at it or away from it, or its GitHub link changes before they approve, the request is voided and you ask again. Poll list_pending_approvals to see the decision. Asking twice for the same site answers the same approval. Try it with dry_run: true.
        """;

    public static void Map(RouteGroupBuilder sites)
    {
        sites.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site.create")
            .WithSummary("Create a site with a name, its host label, its framework (static files or a Next.js app rendered on the server), and optional production and preview environment variables (people only: an agent creates a site with empty environments). It serves nothing until a deployment is promoted.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.NameTaken, SitesErrors.NameReserved, SitesErrors.LimitReached,
                SitesErrors.EnvInvalid, SitesErrors.EnvPeopleOnly, AccessErrors.CsrfFailed)
            .McpTool("create_site", "Create a site", CreateTool);

        sites.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.SitesRead)
            .WithName("site.list")
            .WithSummary("List the project's sites, ordered by name. An agent sees environment variable names only.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_sites", "List sites", ListTool);

        sites.MapGet("/{site}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.SitesRead)
            .WithName("site.get")
            .WithSummary("Get one of the project's sites by name, with its production deployment and environment variables (names only for an agent).")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound)
            .McpTool("get_site", "Get a site", GetTool);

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

        sites.MapPost("/{site}/request_delete", RequestDeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site.request_delete")
            .WithSummary("As an agent, ask a person to delete a site with every deployment, its files and its GitHub link; its custom domains are detached. Nothing is deleted until a member approves it in the console.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, PlatformErrors.AuthForbidden,
                ApprovalErrors.LimitReached, AccessErrors.CsrfFailed)
            .McpTool("delete_site", "Ask to delete a site", DeleteTool, destructive: true);

        sites.MapPost("/{site}/rollback", RollbackAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site.rollback")
            .WithSummary("Point the site's production address back at its previous deployment, at once. A second rollback undoes the first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.NoPreviousDeployment,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("rollback_site", "Roll back a site", RollbackTool);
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
        // Spec 0090, AC-19: an agent never sets an env value, a dry run included.
        if (SiteAgents.IsAgent(tenant) && (HasNames(request.EnvProduction) || HasNames(request.EnvPreview)))
        {
            return SiteAgents.EnvRefused();
        }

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
        return ApiResults.Created($"/v1/sites/{name}", site.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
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
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)))], s => [s.Name, s.Id]));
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
        return site is null ? NotFound(name) : TypedResults.Ok(site.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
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
            return TypedResults.Ok(site.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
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

        return TypedResults.Ok(updated.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        SiteDeletion deletion,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        SiteDeleteResult result;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (site is null)
            {
                return NotFound(name);
            }

            result = await deletion.DeleteAsync(connection, raw, site, null, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await deletion.AfterCommitAsync(result, cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<DeleteRequestAnswer>, ProblemResult>> RequestDeleteAsync(
        [FromRoute(Name = "site")] string name,
        DeleteApprovalRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IApprovalRequests approvals,
        SiteAddresses addresses,
        HttpContext http,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Spec 0067, AC-10: the body first, for any caller, as the other delete requests do.
        var (reason, reasonError) = ApprovalText.Check(request.Reason, "reason");
        if (reasonError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "reason", "invalid", reasonError));
        }

        if (!SiteAgents.IsAgent(tenant))
        {
            return PlatformErrors.AuthForbidden.Problem("Only an agent asks for a delete. Delete it directly.");
        }

        var projectId = SitesSql.ProjectOf(tenant);
        ApprovalRequest asked;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return NotFound(name);
            }

            var parts = await SiteDeletion.PartsAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
            var deployments = await Deployments.DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            asked = SiteDeletion.RequestFor(site, parts, deployments, addresses.Base?.SiteUrl(site.Name), reason, ApprovalAgents.From(http, tenant),
                time.GetUtcNow());
        }

        var ticket = await approvals.RequestAsync(asked, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new DeleteRequestAnswer(new PendingApprovalBody(ticket.Id, ticket.Status, ticket.ExpiresAt)));
    }

    private static async Task<Results<Ok<Site>, ProblemResult>> RollbackAsync(
        [FromRoute(Name = "site")] string name,
        HttpContext http,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        SiteAddresses addresses,
        RouteCache routes,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);

        // Spec 0092, AC-18: asked before the transaction.
        var gone = await SiteImageRebuilds.FindGoneAsync(db, executor, projectId, name, s => s.Previous, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return NotFound(name);
        }

        if (SiteAgents.NextJsChangeRefused(tenant, http, site.Framework, "Rolling back a Next.js site") is { } refused)
        {
            return refused;
        }

        if (site.Previous is not { } previous
            || await Deployments.DeploymentStore.FindAsync(connection, raw, site.Id, previous, cancellationToken, "FOR SHARE").ConfigureAwait(false) is not { } target)
        {
            return SitesErrors.NoPreviousDeployment.Problem($"The site '{name}' has no previous production deployment.");
        }

        // The deployment keeps the kind it was made with, whatever the site's framework is now (spec 0090, AC-15).
        if (SiteAgents.NextJsChangeRefused(tenant, http, target.Kind, "Rolling back to a Next.js deployment") is { } kindRefused)
        {
            return kindRefused;
        }

        var moved = site with { Production = site.Previous, Previous = site.Production, UpdatedAt = now };
        await MovePointersAsync(connection, raw, outbox, audit, tenant.OrganizationId, site, moved, SitePointersMoved.RolledBack, now, cancellationToken).ConfigureAwait(false);
        if (gone == moved.Production && gone is { } rebuild)
        {
            await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, rebuild, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(moved.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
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

    /// <summary>Whether a sent environment holds any name: <c>{}</c> and a missing map hold none.</summary>
    private static bool HasNames(SiteEnvVars? vars) =>
        vars?.Sent is { ValueKind: JsonValueKind.Object } sent && sent.EnumerateObject().Any();

    private static bool SameEnv(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value == pair.Value);
}
