using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.GitHub;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>
/// A site's GitHub link and its aliases (spec 0087, AC-2, AC-3, AC-14, AC-15): <c>site_github_link.get|set|delete|deploy</c>
/// under <c>/v1/sites/{site}/github</c> and <c>site_alias.list</c> at <c>/v1/sites/{site}/aliases</c>, all <c>management</c>
/// in the caller's project, with no agent mark (feature 85 adds them).
/// </summary>
internal static class SiteGitHubLinkEndpoints
{
    public static void Map(RouteGroupBuilder sites)
    {
        sites.MapGet("/{site}/github", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site_github_link.get")
            .WithSummary("Get where a site deploys from on GitHub, with its newest deployment from GitHub.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.GitHubLinkNotFound);

        sites.MapPost("/{site}/github", SetAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site_github_link.set")
            .WithSummary("Link a site to a GitHub repository, a production branch and a folder, so pushes deploy it. Replaces any link it had.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, GitHubErrors.AppNotConfigured,
                GitHubErrors.RepositoryNotFound, GitHubErrors.RateLimited, GitHubErrors.Unavailable, AccessErrors.CsrfFailed);

        sites.MapDelete("/{site}/github", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site_github_link.delete")
            .WithSummary("Remove a site's GitHub link and its aliases. Pushes no longer deploy it; its deployments stay.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.GitHubLinkNotFound,
                AccessErrors.CsrfFailed);

        sites.MapPost("/{site}/github/deploy", DeployAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site_github_link.deploy")
            .WithSummary("Deploy the head of a linked site's branch from GitHub now: the production branch to production, any other branch as a preview.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.GitHubLinkNotFound,
                GitHubErrors.AppNotConfigured, GitHubErrors.RepositoryNotFound, GitHubErrors.BranchNotFound, GitHubErrors.RateLimited, GitHubErrors.Unavailable,
                AccessErrors.CsrfFailed);

        sites.MapGet("/{site}/aliases", ListAliasesAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site_alias.list")
            .WithSummary("List a site's branch and pull request aliases, the stable preview addresses GitHub deploys move, by label.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound);
    }

    private static async Task<Results<Ok<SiteGitHubLink>, ProblemResult>> GetAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        var link = await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        if (link is null)
        {
            return NotLinked(site.Name);
        }

        var last = await SiteGitHubLinkStore.LastDeploymentAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(link.ToWire(site.Name, last));
    }

    private static async Task<Results<Ok<SiteGitHubLink>, ProblemResult>> SetAsync(
        [FromRoute(Name = "site")] string name,
        SetSiteGitHubLinkRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IGitHubSource github,
        IOutboxWriter outbox,
        IAuditWriter audit,
        PreviewAliases aliases,
        RouteCache routes,
        IDryRunContext dryRun,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (GitLinkRules.Check(request.Repository, request.ProductionBranch, request.Folder, "production_branch") is { } invalid)
        {
            return PlatformErrors.ValidationFailed.Problem(invalid);
        }

        var previews = request.Previews ?? SitePreviews.All;
        if (!SitePreviews.IsValid(previews))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "previews", "invalid", "previews is all, pull_requests or none."));
        }

        var projectId = SitesSql.ProjectOf(tenant);
        await using (var check = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, check);
            if (await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false) is null)
            {
                return SiteEndpoints.NotFound(name);
            }

            await check.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        GitHubRepositoryRef repository;
        try
        {
            repository = await github.FindRepositoryAsync(request.Repository!, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubSourceException e)
        {
            return SiteGitHubProblems.From(e, request.Repository!);
        }

        var folder = GitLinkRules.Folder(request.Folder)!;
        var branch = request.ProductionBranch!;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (conn, tx) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(conn, tx, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        var before = await SiteGitHubLinkStore.FindAsync(conn, tx, site.Id, cancellationToken).ConfigureAwait(false);
        if (before is not null && before.RepositoryId == repository.RepositoryId && before.Repository == repository.FullName
            && before.ProductionBranch == branch && before.Folder == folder && before.Previews == previews)
        {
            var last = await SiteGitHubLinkStore.LastDeploymentAsync(conn, tx, site.Id, cancellationToken).ConfigureAwait(false);
            await idempotency.MarkCommittedAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(before.ToWire(site.Name, last));
        }

        var link = new SiteLinkRow(site.Id, projectId, repository.RepositoryId, repository.FullName, branch, folder, previews, before?.CreatedAt ?? now, now);
        await SiteGitHubLinkStore.UpsertAsync(conn, tx, link, cancellationToken).ConfigureAwait(false);
        var definition = before is null ? SiteGitHubLinkChanged.Created : SiteGitHubLinkChanged.Updated;
        await WriteEventAsync(outbox, audit, conn, tx, definition, tenant.OrganizationId, site.Name, before, link, now, cancellationToken).ConfigureAwait(false);

        // AC-2: the aliases the new link ends go with it.
        var removed = await aliases.DeleteAsync(conn, tx, tenant.OrganizationId, site, alias =>
            before is not null && (before.RepositoryId != link.RepositoryId
                || previews == SitePreviews.None
                || (alias.Kind == AliasRow.BranchKind && (alias.Branch == link.ProductionBranch || previews == SitePreviews.PullRequests))),
            now, cancellationToken).ConfigureAwait(false);
        var lastDeployment = await SiteGitHubLinkStore.LastDeploymentAsync(conn, tx, site.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (removed > 0 && !dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(link.ToWire(site.Name, lastDeployment));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "site")] string name,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        PreviewAliases aliases,
        RouteCache routes,
        IDryRunContext dryRun,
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
            return SiteEndpoints.NotFound(name);
        }

        var before = await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        if (before is null)
        {
            return NotLinked(site.Name);
        }

        await SiteGitHubLinkStore.DeleteAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        await WriteEventAsync(outbox, audit, connection, raw, SiteGitHubLinkChanged.Deleted, tenant.OrganizationId, site.Name, before, null, now, cancellationToken)
            .ConfigureAwait(false);
        var removed = await aliases.DeleteAsync(connection, raw, tenant.OrganizationId, site, _ => true, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (removed > 0 && !dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<SiteGitHubDeploy>, ProblemResult>> DeployAsync(
        [FromRoute(Name = "site")] string name,
        DeploySiteGitHubRequest request,
        SitesDbContext db,
        ITenantContext tenant,
        IGitHubSource github,
        IJobQueue queue,
        IDryRunContext dryRun,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (request.Branch is { } asked && !GitLinkRules.IsBranch(asked))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "branch", "invalid",
                $"branch is a valid git branch name of 1 to {GitLinkRules.MaxBranchBytes} bytes."));
        }

        var projectId = SitesSql.ProjectOf(tenant);
        SiteRow site;
        SiteLinkRow link;
        await using (var check = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, check);
            var found = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return SiteEndpoints.NotFound(name);
            }

            site = found;
            var linked = await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return NotLinked(site.Name);
            }

            link = linked;
            await check.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var branch = request.Branch ?? link.ProductionBranch;
        GitHubRepositoryRef repository;
        string commit;
        try
        {
            repository = await github.FindRepositoryAsync(link.Repository, cancellationToken).ConfigureAwait(false);
            if (repository.RepositoryId != link.RepositoryId)
            {
                return Moved(link.Repository);
            }

            var head = await github.ResolveHeadAsync(repository, branch, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                return GitHubErrors.BranchNotFound.Problem($"The repository {link.Repository} has no branch {branch}, or it is empty.");
            }

            commit = head;
        }
        catch (GitHubSourceException e)
        {
            return e.Failure is GitHubSourceFailure.NotFound or GitHubSourceFailure.Forbidden ? Moved(link.Repository) : SiteGitHubProblems.From(e, link.Repository);
        }

        var target = branch == link.ProductionBranch ? SiteDeploymentSources.Production : SiteDeploymentSources.Preview;
        var answer = new SiteGitHubDeploy(branch, commit, target);
        if (dryRun.Active)
        {
            return TypedResults.Ok(answer);
        }

        var deliveryId = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (conn, tx) = SitesSql.Raw(db, transaction);
        await queue.EnqueueAsync(conn, tx, SitesJobs.DeployPush,
            new DeploySitePush(projectId, site.Id, deliveryId, repository.InstallationId, repository.RepositoryId, repository.FullName, branch, commit,
                time.GetUtcNow(), target, FromPush: false),
            new EnqueueOptions { DedupeKey = $"site_deploy_now:{site.Id}:{deliveryId}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await idempotency.MarkCommittedAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(answer);
    }

    private static async Task<Results<Ok<Page<SiteAlias>>, ProblemResult>> ListAliasesAsync(
        [FromRoute(Name = "site")] string name,
        PageRequest page,
        SitesDbContext db,
        ITenantContext tenant,
        SiteAddresses addresses,
        CancellationToken cancellationToken)
    {
        string? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !AliasLabels.IsValid(keys[0].GetString()))
            {
                throw PageRequest.InvalidCursor();
            }

            after = keys[0].GetString();
        }

        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        var rows = await AliasStore.ListAsync(connection, raw, site.Id, cancellationToken, after, page.Limit + 1).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(site.Name, addresses.Base))], a => [a.Label]));
    }

    private static ProblemResult Moved(string repository) =>
        GitHubErrors.RepositoryNotFound.Problem(
            $"The GitHub App can no longer read {repository}: it was renamed, moved or deleted, or the App was removed from it. Link the site again.");

    private static ProblemResult NotLinked(string site) =>
        SitesErrors.GitHubLinkNotFound.Problem($"The site {site} is not linked to a GitHub repository.");

    private static async Task WriteEventAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction raw,
        EventDefinition<SiteGitHubLinkChanged> definition, OrganizationId? organizationId, string site, SiteLinkRow? before, SiteLinkRow? after,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shown = after ?? before!;
        await outbox.WriteAsync(connection, raw, definition, organizationId, shown.ProjectId, null, shown.Changed(site), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(definition.Type, "site", shown.SiteId.ToString(),
            AuditDiff.Of(before?.AuditFields(), after?.AuditFields()), organizationId, shown.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Turns a failed call to GitHub into a link endpoint's problem (spec 0087, AC-2, AC-14), as spec 0066 does for functions.</summary>
internal static class SiteGitHubProblems
{
    public static ProblemResult From(GitHubSourceException exception, string repository)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Failure switch
        {
            GitHubSourceFailure.NotConfigured => GitHubErrors.AppNotConfigured.Problem("This instance has no GitHub App yet. An admin sets one up in the console's settings."),
            GitHubSourceFailure.NotFound or GitHubSourceFailure.Forbidden => GitHubErrors.RepositoryNotFound.Problem(
                $"The GitHub App is not installed on {repository}, does not have it selected, or it does not exist."),
            GitHubSourceFailure.RateLimited => GitHubErrors.RateLimited.Problem("GitHub's rate limit was reached.")
                .WithHeader("Retry-After", ((int)Math.Ceiling((exception.RetryAfter ?? TimeSpan.FromSeconds(60)).TotalSeconds)).ToString(CultureInfo.InvariantCulture)),
            _ => GitHubErrors.Unavailable.Problem("GitHub did not answer as expected. Try again in a moment."),
        };
    }
}
