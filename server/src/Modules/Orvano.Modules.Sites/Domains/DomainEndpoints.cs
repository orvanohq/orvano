using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Builds;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Sites.Domains;

/// <summary>A new custom domain.</summary>
internal sealed class CreateDomainRequest
{
    /// <summary>The host name, such as <c>shop.example.com</c>; a Unicode name is taken in its <c>xn--</c> form.</summary>
    [Required]
    public string? Domain { get; init; }

    /// <summary>What it routes to once verified: a site, a site with one pinned deployment, or a function. Omit to attach it later.</summary>
    public DomainTargetRequest? Target { get; init; }
}

/// <summary>A change to a domain's target.</summary>
internal sealed class UpdateDomainRequest
{
    /// <summary>The new target, or null to detach the domain. Required.</summary>
    public Optional<DomainTargetRequest?> Target { get; init; }
}

/// <summary>The <c>/v1/domains</c> endpoints (spec 0083, AC-3, AC-4 and AC-5), all <c>management</c> in the caller's project.</summary>
internal static class DomainEndpoints
{
    public static void Map(RouteGroupBuilder domains)
    {
        domains.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("domain.create")
            .WithSummary("Add a custom domain to the project, optionally attached to a site, a pinned site deployment or a function. The answer names the TXT record that proves you own it and the record that points it at this server; it routes once verified.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.DomainInvalid, SitesErrors.DomainReserved,
                SitesErrors.DomainAlreadyAdded, SitesErrors.DomainLimitReached, SitesErrors.DomainTargetNotFound, AccessErrors.CsrfFailed);

        domains.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("domain.list")
            .WithSummary("List the project's custom domains, ordered by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        domains.MapGet("/{domain}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("domain.get")
            .WithSummary("Get one of the project's custom domains by name, with its records, status and last check.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.DomainNotFound);

        domains.MapPatch("/{domain}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("domain.update")
            .WithSummary("Attach a custom domain to a site, a pinned site deployment or a function, or detach it with a null target.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.DomainNotFound, SitesErrors.DomainTargetNotFound,
                AccessErrors.CsrfFailed);

        domains.MapDelete("/{domain}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("domain.delete")
            .WithSummary("Remove a custom domain from the project. It stops routing at once and the name is free for any project.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.DomainNotFound, AccessErrors.CsrfFailed);

        domains.MapPost("/{domain}/verify", VerifyAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("domain.verify")
            .WithSummary("Check the domain's TXT record now. A found record verifies the domain; the answer's verification.result says what the check found.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.DomainNotFound, SitesErrors.DomainVerifyTooSoon,
                AccessErrors.CsrfFailed);
    }

    private static ProblemResult NotFound(string name) => SitesErrors.DomainNotFound.Problem($"The project holds no domain named '{name}'.");

    private static async Task<Results<Created<Domain>, ProblemResult>> CreateAsync(
        CreateDomainRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IFunctionDirectory functions,
        DomainChecks checks,
        DomainRouting routing,
        DomainRoutes routes,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value.Domains;
        if (!DomainNames.TryNormalize(request.Domain, settings.AllowLocalNames, out var name, out var reason))
        {
            return SitesErrors.DomainInvalid.Problem(reason);
        }

        // A name an older version took may be longer: only adding one checks this, so it can still be read and deleted.
        if (name.Length > DomainNames.MaxAddedLength)
        {
            return SitesErrors.DomainInvalid.Problem(
                $"domain must be at most {DomainNames.MaxAddedLength} characters in its ASCII form, so the name of its TXT record fits DNS.");
        }

        if (DomainNames.IsReserved(name, routing.Hosts))
        {
            return SitesErrors.DomainReserved.Problem($"The name '{name}' is one this instance answers on itself.");
        }

        if (TargetShape(request.Target) is { } shapeProblem)
        {
            return shapeProblem;
        }

        var projectId = SitesSql.ProjectOf(tenant);
        var gone = await FindGoneAsync(db, executor, projectId, request.Target, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var target = await ResolveTargetAsync(connection, raw, functions, projectId, request.Target, cancellationToken).ConfigureAwait(false);
        if (target.Problem is { } targetProblem)
        {
            return targetProblem;
        }

        await SitesSql.LockDomainsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        if (await DomainStore.CountAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false) >= settings.MaxPerProject)
        {
            return SitesErrors.DomainLimitReached.Problem(
                $"The project already holds {settings.MaxPerProject} custom domains, the most this instance allows (Sites:Domains:MaxPerProject).");
        }

        var row = new DomainRow(DomainId.New(), projectId, name, DomainRow.Pending, DomainTokens.New(), target.SiteId, target.SiteName, target.DeploymentId,
            target.FunctionId, now, null, null, null, now, null, now, now);
        try
        {
            await using (var savepoint = SitesSql.Command("SAVEPOINT domain_insert", connection, raw))
            {
                await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await DomainStore.InsertAsync(connection, raw, row, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (SitesSql.IsUniqueViolation(exception, SitesDbContext.DomainIndex))
        {
            return SitesErrors.DomainAlreadyAdded.Problem($"The project already holds '{name}'.");
        }

        await checks.WriteEventAsync(connection, raw, DomainChanged.Created, tenant.OrganizationId, null, row, null, now, cancellationToken).ConfigureAwait(false);
        if (gone is { } rebuild)
        {
            await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, rebuild, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.Created($"/v1/domains/{name}", row.ToWire(routing.Records, target.FunctionName));
    }

    private static async Task<Ok<Page<Domain>>> ListAsync(PageRequest page, SitesDbContext db, ITenantContext tenant, IFunctionDirectory functions,
        DomainRouting routing, CancellationToken cancellationToken)
    {
        string? afterName = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || keys[1].ValueKind != JsonValueKind.String
                || !DomainId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterName = keys[0].GetString();
            afterId = id.Value;
        }

        var projectId = SitesSql.ProjectOf(tenant);
        List<DomainRow> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            rows = await DomainStore.ListAsync(connection, raw, projectId, afterName, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var names = await functions.NamesAsync(projectId, [.. rows.Where(r => r.FunctionId is not null).Select(r => r.FunctionId!.Value)], cancellationToken)
            .ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(routing.Records, FunctionName(r, names)))], d => [d.Name, d.Id]));
    }

    private static async Task<Results<Ok<Domain>, ProblemResult>> GetAsync(
        [FromRoute(Name = "domain")] string domain,
        SitesDbContext db,
        ITenantContext tenant,
        IFunctionDirectory functions,
        DomainRouting routing,
        IOptions<SitesOptions> options,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        var row = await ReadAsync(db, projectId, domain, options.Value.Domains, cancellationToken).ConfigureAwait(false);
        return row is null ? NotFound(domain) : TypedResults.Ok(await AnswerAsync(row, functions, routing, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Results<Ok<Domain>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "domain")] string domain,
        UpdateDomainRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IFunctionDirectory functions,
        DomainChecks checks,
        DomainRouting routing,
        DomainRoutes routes,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!request.Target.HasValue)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "target", "required",
                "target is required: a site, a site with deployment_id, a function, or null to detach."));
        }

        if (TargetShape(request.Target.Value) is { } shapeProblem)
        {
            return shapeProblem;
        }

        if (!DomainNames.TryNormalize(domain, options.Value.Domains.AllowLocalNames, out var name, out _))
        {
            return NotFound(domain);
        }

        var projectId = SitesSql.ProjectOf(tenant);
        var gone = await FindGoneAsync(db, executor, projectId, request.Target.Value, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);

        // The site's row before the domain's, the order a site delete takes them in.
        var target = await ResolveTargetAsync(connection, raw, functions, projectId, request.Target.Value, cancellationToken).ConfigureAwait(false);
        var row = await DomainStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (row is null)
        {
            return NotFound(domain);
        }

        if (target.Problem is { } targetProblem)
        {
            return targetProblem;
        }

        if (row.SiteId == target.SiteId && row.DeploymentId == target.DeploymentId && row.FunctionId == target.FunctionId)
        {
            // Nothing changes: no event, no audit row, and the answer is the domain as it is. Only an image that is gone is built again.
            if (gone is { } lost)
            {
                await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, lost, now, cancellationToken).ConfigureAwait(false);
            }

            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(row.ToWire(routing.Records, target.FunctionName));
        }

        var after = row with
        {
            SiteId = target.SiteId,
            SiteName = target.SiteName,
            DeploymentId = target.DeploymentId,
            FunctionId = target.FunctionId,
            UpdatedAt = now,
        };
        await DomainStore.SetTargetAsync(connection, raw, after, cancellationToken).ConfigureAwait(false);
        await checks.WriteEventAsync(connection, raw, DomainChanged.Updated, tenant.OrganizationId, row, after, null, now, cancellationToken).ConfigureAwait(false);
        if (gone is { } rebuild)
        {
            await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, rebuild, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(after.ToWire(routing.Records, target.FunctionName));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "domain")] string domain,
        SitesDbContext db,
        ITenantContext tenant,
        DomainChecks checks,
        DomainRoutes routes,
        IDryRunContext dryRun,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!DomainNames.TryNormalize(domain, options.Value.Domains.AllowLocalNames, out var name, out _))
        {
            return NotFound(domain);
        }

        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var row = await DomainStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (row is null)
        {
            return NotFound(domain);
        }

        await DomainStore.DeleteAsync(connection, raw, row.Id, cancellationToken).ConfigureAwait(false);
        await checks.WriteEventAsync(connection, raw, DomainChanged.Deleted, tenant.OrganizationId, row, null, null, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<Domain>, ProblemResult>> VerifyAsync(
        [FromRoute(Name = "domain")] string domain,
        SitesDbContext db,
        ITenantContext tenant,
        IFunctionDirectory functions,
        DomainChecks checks,
        DomainRouting routing,
        DomainRoutes routes,
        VerifyRate rate,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value.Domains;
        var projectId = SitesSql.ProjectOf(tenant);
        var row = await ReadAsync(db, projectId, domain, settings, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return NotFound(domain);
        }

        var now = time.GetUtcNow();
        var cooldown = TimeSpan.FromSeconds(settings.VerifyCooldownSeconds);
        if (row.CheckedAt is { } checkedAt && now - checkedAt < cooldown)
        {
            return TooSoon(cooldown - (now - checkedAt), $"The domain '{row.Name}' was checked less than {settings.VerifyCooldownSeconds} seconds ago.");
        }

        if (!rate.TryTake(projectId, now, settings.VerifiesPerMinute, out var wait))
        {
            return TooSoon(wait, $"The project made {settings.VerifiesPerMinute} verify calls this minute, the most this instance allows (Sites:Domains:VerifiesPerMinute).");
        }

        if (dryRun.Active)
        {
            // A dry run does no lookup: it answers the domain as it is.
            return TypedResults.Ok(await AnswerAsync(row, functions, routing, cancellationToken).ConfigureAwait(false));
        }

        var answer = await checks.LookAsync(row, cancellationToken).ConfigureAwait(false);
        now = time.GetUtcNow();
        CheckStep step;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            var locked = await DomainStore.FindByIdAsync(connection, raw, projectId, row.Id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (locked is null || locked.Token != row.Token)
            {
                return NotFound(domain);
            }

            if (locked.CheckedAt != row.CheckedAt)
            {
                // Another check ended while this lookup ran: its answer is the newer one, and the domain is answered as it is.
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(await AnswerAsync(locked, functions, routing, cancellationToken).ConfigureAwait(false));
            }

            step = await checks.ApplyAsync(connection, raw, locked, answer, tenant.OrganizationId, DomainChecks.ByVerify, now, cancellationToken).ConfigureAwait(false);
            if (step.Event is null)
            {
                await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (step.Event is not null)
        {
            await routes.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(await AnswerAsync(step.After, functions, routing, cancellationToken).ConfigureAwait(false));
    }

    private static ProblemResult TooSoon(TimeSpan wait, string detail)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        return SitesErrors.DomainVerifyTooSoon.Problem(detail).WithHeader(HeaderNames.RetryAfter, seconds.ToString(CultureInfo.InvariantCulture));
    }

    private static async Task<DomainRow?> ReadAsync(SitesDbContext db, ProjectId projectId, string domain, SiteDomainOptions settings, CancellationToken cancellationToken)
    {
        if (!DomainNames.TryNormalize(domain, settings.AllowLocalNames, out var name, out _))
        {
            return null;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var row = await DomainStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    private static async Task<Domain> AnswerAsync(DomainRow row, IFunctionDirectory functions, DomainRouting routing, CancellationToken cancellationToken)
    {
        string? functionName = null;
        if (row.FunctionId is { } functionId)
        {
            var names = await functions.NamesAsync(row.ProjectId, [functionId], cancellationToken).ConfigureAwait(false);
            functionName = names.GetValueOrDefault(functionId);
        }

        return row.ToWire(routing.Records, functionName);
    }

    private static string? FunctionName(DomainRow row, IReadOnlyDictionary<FunctionId, string> names) =>
        row.FunctionId is { } id ? names.GetValueOrDefault(id) : null;

    /// <summary>The target's shape (AC-3): exactly one of a site (with an optional deployment) or a function.</summary>
    private static ProblemResult? TargetShape(DomainTargetRequest? target)
    {
        if (target is null)
        {
            return null;
        }

        var site = !string.IsNullOrEmpty(target.Site);
        var function = !string.IsNullOrEmpty(target.Function);
        if (site == function)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "target", "invalid_format",
                "target names exactly one of site (with an optional deployment_id) or function."));
        }

        if (target.DeploymentId is not null && !site)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "target.deployment_id", "invalid_format",
                "target.deployment_id pins a site's deployment, so it needs target.site."));
        }

        return null;
    }

    // Spec 0092, AC-18: the deployment the target pins, when its image is gone. Asked before the transaction, so before any lock.
    private static async Task<SiteDeploymentId?> FindGoneAsync(SitesDbContext db, IExecutorClient executor, ProjectId projectId, DomainTargetRequest? target,
        CancellationToken cancellationToken) =>
        target is { Site: { Length: > 0 } site, DeploymentId: { } pinned }
            ? await SiteImageRebuilds.FindGoneAsync(db, executor, projectId, site, _ => pinned, cancellationToken).ConfigureAwait(false)
            : null;

    private static async Task<ResolvedTarget> ResolveTargetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IFunctionDirectory functions,
        ProjectId projectId, DomainTargetRequest? target, CancellationToken cancellationToken)
    {
        if (target is null)
        {
            return new ResolvedTarget(null, null, null, null, null, null);
        }

        if (!string.IsNullOrEmpty(target.Site))
        {
            var site = await SiteStore.FindAsync(connection, transaction, projectId, target.Site, cancellationToken, "FOR SHARE").ConfigureAwait(false);
            if (site is null)
            {
                return ResolvedTarget.Missing($"The project has no site named '{target.Site}'.");
            }

            if (target.DeploymentId is { } deploymentId
                && await DeploymentStore.FindAsync(connection, transaction, site.Id, deploymentId, cancellationToken).ConfigureAwait(false) is null)
            {
                return ResolvedTarget.Missing($"The site '{site.Name}' has no deployment {deploymentId}.");
            }

            return new ResolvedTarget(site.Id, site.Name, target.DeploymentId, null, null, null);
        }

        var function = await functions.FindAsync(projectId, target.Function!, cancellationToken).ConfigureAwait(false);
        return function is { } functionId
            ? new ResolvedTarget(null, null, null, functionId, target.Function, null)
            : ResolvedTarget.Missing($"The project has no function named '{target.Function}'.");
    }

    private sealed record ResolvedTarget(SiteId? SiteId, string? SiteName, SiteDeploymentId? DeploymentId, FunctionId? FunctionId, string? FunctionName,
        ProblemResult? Problem)
    {
        public static ResolvedTarget Missing(string detail) => new(null, null, null, null, null, SitesErrors.DomainTargetNotFound.Problem(detail));
    }
}

/// <summary>Verify calls per project a minute on this process (spec 0083, AC-5), a fixed window in memory.</summary>
internal sealed class VerifyRate
{
    private const int MaxTracked = 100_000;

    private readonly ConcurrentDictionary<ProjectId, Window> _windows = new();

    public bool TryTake(ProjectId project, DateTimeOffset now, int max, out TimeSpan wait)
    {
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        if (_windows.Count > MaxTracked)
        {
            // Counts of this minute stay, so the map can pass the cap: only by projects that hold a domain and checked it this minute.
            foreach (var entry in _windows)
            {
                if (entry.Value.Start < minute)
                {
                    _windows.TryRemove(entry);
                }
            }
        }

        // A call that read the clock before the minute turned counts in the current window and never brings the old one back.
        var window = _windows.AddOrUpdate(project, _ => new Window(minute, 1), (_, w) => w.Start >= minute ? w with { Count = w.Count + 1 } : new Window(minute, 1));
        wait = window.Start.AddMinutes(1) - now;
        return window.Count <= max;
    }

    /// <summary>How many projects are counted now (tests).</summary>
    internal int Tracked => _windows.Count;

    /// <summary>Forgets every window (tests).</summary>
    public void Clear() => _windows.Clear();

    private sealed record Window(DateTimeOffset Start, int Count);
}
