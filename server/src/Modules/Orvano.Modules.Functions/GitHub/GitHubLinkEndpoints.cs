using System.Globalization;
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
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>
/// A function's GitHub link (spec 0066, AC-8, AC-10): <c>function_github_link.get|set|delete|deploy</c> under
/// <c>/v1/functions/{function}/github</c>, all <c>management</c> in the caller's project.
/// </summary>
internal static class GitHubLinkEndpoints
{
    private const string GetTool = """
        Read where a function deploys from on GitHub: repository (owner/name), branch, folder (empty for the repository root), and last_build, the function's newest build from GitHub (id, status, git_commit, created_at). Answers function_github_link.not_found when the function is not linked.
        """;

    private const string SetTool = """
        Link a function to a GitHub repository, branch and folder, so each push to that branch that changes the folder builds and deploys it. repository is owner/name and the instance's GitHub App must be installed on it; folder is the path inside the repository that holds the function (empty for the root). Replaces any link the function had. Needs an agent token with the admin scope, since a link changes what runs.
        """;

    private const string DeployTool = """
        Build and deploy a linked function now from the head of its branch on GitHub, without waiting for a push. Answers the new build (status queued); follow it with get_function_build. Needs an agent token with the admin scope.
        """;

    public static void Map(RouteGroupBuilder functions)
    {
        functions.MapGet("/{function}/github", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_github_link.get")
            .WithSummary("Get where a function deploys from on GitHub, with its newest build from GitHub.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.GitHubLinkNotFound)
            .McpTool("get_function_github_link", "Get a function's GitHub link", GetTool);

        functions.MapPost("/{function}/github", SetAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_github_link.set")
            .WithSummary("Link a function to a GitHub repository, branch and folder, so pushes to the branch build and deploy it. Replaces any link it had.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, GitHubErrors.AppNotConfigured,
                GitHubErrors.RepositoryNotFound, GitHubErrors.RateLimited, GitHubErrors.Unavailable, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("link_function_github", "Link a function to GitHub", SetTool);

        functions.MapDelete("/{function}/github", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("function_github_link.delete")
            .WithSummary("Remove a function's GitHub link. Pushes no longer deploy it; its builds and deployments stay.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.GitHubLinkNotFound,
                AccessErrors.CsrfFailed);

        functions.MapPost("/{function}/github/deploy", DeployAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_github_link.deploy")
            .WithSummary("Build and deploy a linked function now from the head of its branch on GitHub.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.GitHubLinkNotFound,
                FunctionsErrors.BuildLimitReached, FunctionsErrors.SourceInvalid, FunctionsErrors.SourceTooLarge, GitHubErrors.AppNotConfigured,
                GitHubErrors.RepositoryNotFound, GitHubErrors.BranchNotFound, GitHubErrors.RateLimited, GitHubErrors.Unavailable,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("deploy_function_github", "Deploy a function from GitHub now", DeployTool);
    }

    private static async Task<Results<Ok<FunctionGitHubLink>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var link = await GitHubLinkStore.FindAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
        if (link is null)
        {
            return NotLinked(function.Name);
        }

        var last = await GitHubLinkStore.LastBuildAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(link.ToWire(function.Name, last));
    }

    private static async Task<Results<Ok<FunctionGitHubLink>, ProblemResult>> SetAsync(
        [FromRoute(Name = "function")] string name,
        SetFunctionGitHubLinkRequest request,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IGitHubSource github,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (LinkRules.Check(request.Repository, request.Branch, request.Folder) is { } invalid)
        {
            return PlatformErrors.ValidationFailed.Problem(invalid);
        }

        if (InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("Linking a function to GitHub changes what runs");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using (var check = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, check);
            if (await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false) is null)
            {
                return FunctionEndpoints.NotFound(name);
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
            return GitHubLinkProblems.From(e, request.Repository!);
        }

        var folder = LinkRules.Folder(request.Folder)!;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (conn, tx) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(conn, tx, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var before = await GitHubLinkStore.FindAsync(conn, tx, function.Id, cancellationToken).ConfigureAwait(false);
        if (before is not null && before.RepositoryId == repository.RepositoryId && before.Repository == repository.FullName
            && before.Branch == request.Branch && before.Folder == folder)
        {
            var last = await GitHubLinkStore.LastBuildAsync(conn, tx, function.Id, cancellationToken).ConfigureAwait(false);
            await idempotency.MarkCommittedAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(before.ToWire(function.Name, last));
        }

        var link = new GitHubLinkRow(function.Id, projectId, repository.RepositoryId, repository.FullName, request.Branch!, folder, before?.CreatedAt ?? now, now);
        await GitHubLinkStore.UpsertAsync(conn, tx, link, cancellationToken).ConfigureAwait(false);
        var definition = before is null ? FunctionGitHubLinkChanged.Created : FunctionGitHubLinkChanged.Updated;
        await WriteEventAsync(outbox, audit, conn, tx, definition, tenant.OrganizationId, function.Name, before, link, now, cancellationToken).ConfigureAwait(false);
        var lastBuild = await GitHubLinkStore.LastBuildAsync(conn, tx, function.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(link.ToWire(function.Name, lastBuild));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var before = await GitHubLinkStore.FindAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
        if (before is null)
        {
            return NotLinked(function.Name);
        }

        await GitHubLinkStore.DeleteAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
        await WriteEventAsync(outbox, audit, connection, raw, FunctionGitHubLinkChanged.Deleted, tenant.OrganizationId, function.Name, before, null, now,
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    private static async Task<Results<Created<FunctionBuild>, ProblemResult>> DeployAsync(
        [FromRoute(Name = "function")] string name,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IGitHubSource github,
        GitBuilds builds,
        GitHubSourceFetch fetch,
        IDryRunContext dryRun,
        RuntimeImages images,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("Deploying a function from GitHub changes what runs");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        FunctionRow function;
        GitHubLinkRow link;
        await using (var check = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, check);
            var found = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return FunctionEndpoints.NotFound(name);
            }

            function = found;
            var linked = await GitHubLinkStore.FindAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
            if (linked is null)
            {
                return NotLinked(function.Name);
            }

            link = linked;
            if (await CapAsync(connection, raw, projectId, options.Value.Builds.MaxActivePerProject, cancellationToken).ConfigureAwait(false) is { } full)
            {
                return full;
            }

            await check.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        GitHubRepositoryRef repository;
        string commit;
        try
        {
            repository = await github.FindRepositoryAsync(link.Repository, cancellationToken).ConfigureAwait(false);
            if (repository.RepositoryId != link.RepositoryId)
            {
                return Moved(link.Repository);
            }

            var head = await github.ResolveHeadAsync(repository, link.Branch, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                return GitHubErrors.BranchNotFound.Problem($"The repository {link.Repository} has no branch {link.Branch}, or it is empty.");
            }

            commit = head;
        }
        catch (GitHubSourceException e)
        {
            return e.Failure is GitHubSourceFailure.NotFound or GitHubSourceFailure.Forbidden ? Moved(link.Repository) : GitHubLinkProblems.From(e, link.Repository);
        }

        var now = time.GetUtcNow();
        var source = new GitSource(link.RepositoryId, repository.FullName, link.Branch, link.Folder, commit, now, CheckOrder: false);
        if (dryRun.Active)
        {
            // Spec 0066, AC-10: a dry run resolves the head and downloads nothing.
            var runtime = FunctionRuntimes.Find(function.Runtime)!;
            var planned = new BuildRow(BuildId.New(), projectId, function.Id, runtime.Id, images.Reference(runtime), null, null, BuildStatus.Queued, null, null,
                "github", 0, GitBuilds.EmptySha256, 0, 0, false, now, null, null, true, null, source.Wire);
            return ApiResults.Created($"/v1/functions/{function.Name}/builds/{planned.Id}", planned.ToWire(function.Name));
        }

        string tempPath;
        PackedSource packed;
        try
        {
            (tempPath, packed) = await fetch.FetchAsync(repository, commit, link.Folder, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubSourceException e) when (e.Failure == GitHubSourceFailure.TooLarge)
        {
            return FunctionsErrors.SourceTooLarge.Problem("The commit's archive is larger than Functions:GitHub:MaxArchiveMb.");
        }
        catch (GitHubSourceException e)
        {
            return e.Failure is GitHubSourceFailure.NotFound or GitHubSourceFailure.Forbidden ? Moved(link.Repository) : GitHubLinkProblems.From(e, link.Repository);
        }
        catch (SourceTooLargeException e)
        {
            return FunctionsErrors.SourceTooLarge.Problem(e.Message);
        }
        catch (SourceRefusedException e)
        {
            return FunctionsErrors.SourceInvalid.Problem($"The commit {commit} breaks a source rule: {e.Message}.");
        }

        var result = await builds.QueueAsync(projectId, function.Id, source, tempPath, packed, cancellationToken).ConfigureAwait(false);
        if (result.CapFull)
        {
            return FunctionsErrors.BuildLimitReached.Problem("The project already has the most queued or running builds this instance allows (Functions:Builds:MaxActivePerProject).");
        }

        if (result.Build is not { } build)
        {
            return result.FunctionName is null ? FunctionEndpoints.NotFound(name) : NotLinked(result.FunctionName);
        }

        return ApiResults.Created($"/v1/functions/{function.Name}/builds/{build.Id}", build.ToWire(function.Name));
    }

    private static async Task<ProblemResult?> CapAsync(NpgsqlConnection connection, NpgsqlTransaction raw, ProjectId projectId, int max,
        CancellationToken cancellationToken)
    {
        var active = await BuildStore.CountActiveAsync(connection, raw, projectId, buildingOnly: false, cancellationToken).ConfigureAwait(false);
        return active >= max
            ? FunctionsErrors.BuildLimitReached.Problem(string.Create(CultureInfo.InvariantCulture,
                $"The project already has {active} queued or running builds, the most this instance allows (Functions:Builds:MaxActivePerProject)."))
            : null;
    }

    private static ProblemResult Moved(string repository) =>
        GitHubErrors.RepositoryNotFound.Problem(
            $"The GitHub App can no longer read {repository}: it was renamed, moved or deleted, or the App was removed from it. Link the function again.");

    private static ProblemResult NotLinked(string function) =>
        FunctionsErrors.GitHubLinkNotFound.Problem($"The function {function} is not linked to a GitHub repository.");

    private static async Task WriteEventAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction raw,
        EventDefinition<FunctionGitHubLinkChanged> definition, OrganizationId? organizationId, string function, GitHubLinkRow? before, GitHubLinkRow? after,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shown = after ?? before!;
        await outbox.WriteAsync(connection, raw, definition, organizationId, shown.ProjectId, null,
            new FunctionGitHubLinkChanged(shown.FunctionId, function, shown.RepositoryId, shown.Repository, shown.Branch, shown.Folder), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(definition.Type, "function", shown.FunctionId.ToString(),
            AuditDiff.Of(before?.AuditFields(), after?.AuditFields()), organizationId, shown.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Turns a failed call to GitHub into a link endpoint's problem (spec 0066, AC-8, AC-10).</summary>
internal static class GitHubLinkProblems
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
