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
using Orvano.Infrastructure.Archives;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Functions.Deployments;

/// <summary>A deployment to make from a succeeded build of the function.</summary>
internal sealed class CreateDeploymentRequest
{
    /// <summary>The succeeded build of this function to deploy (bld_...).</summary>
    [Required]
    public string? Build { get; init; }

    /// <summary>Whether the function's calls run it from now on. Default true.</summary>
    public bool? Activate { get; init; }
}

/// <summary>Files to build and deploy without an archive.</summary>
internal sealed class DeployRequest
{
    /// <summary>1 to 1000 files making up the function's folder.</summary>
    [Required]
    public IReadOnlyList<DeployFile>? Files { get; init; }
}

/// <summary>One file of an inline deploy.</summary>
internal sealed class DeployFile
{
    /// <summary>Its path relative to the function's folder, such as index.js or lib/main.dart: no leading /, no .. or . segment, no backslash, at most 1024 bytes.</summary>
    [Required]
    public string? Path { get; init; }

    /// <summary>Its content: text when encoding is utf8, else base64.</summary>
    [Required(AllowEmptyStrings = true)]
    public string? Content { get; init; }

    /// <summary>utf8 (the default) or base64.</summary>
    public string? Encoding { get; init; }

    /// <summary>Whether the file is executable (mode 0755 instead of 0644). Default false.</summary>
    public bool? Executable { get; init; }
}

/// <summary>
/// The deployment endpoints of spec 0060 (AC-3 to AC-6), all <c>management</c> in the caller's project: the inline deploy
/// and <c>/v1/functions/{function}/deployments</c>. Every change takes the function's row lock first.
/// </summary>
internal static class DeploymentEndpoints
{
    private const string DeployTool = """
        Build and deploy a function from files, with no archive: files is 1 to 1000 items of path (relative to the function's folder, such as index.js, package.json or lib/main.dart), content (text, or base64 with encoding base64) and executable (default false), at most 5 MiB in all. This queues a build exactly like an upload; when it succeeds it becomes the function's active deployment, unless a newer one is active. Follow it with get_function_build_logs until done, then read the build: deployment_id names its deployment. Each call replaces nothing: every deployment is kept and activate_function_deployment switches between them.
        """;

    private const string ListTool = """
        List one function's deployments, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Each shows its ID (dpl_...), the build it runs, the runtime, whether it is active (the one the function's calls run), and when it was made and last activated.
        """;

    private const string ActivateTool = """
        Make one of a function's deployments the active one: the function's next call runs it, with no rebuild. This is the rollback: pass an older deployment's ID from list_function_deployments. Activating the active deployment changes nothing.
        """;

    public static void Map(RouteGroupBuilder functions, long maxInlineBody)
    {
        functions.MapPost("/{function}/deploy", DeployAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function.deploy")
            .WithSummary("Build a function from inline files and deploy it when the build succeeds, as an upload with deploy=true does.")
            .WithJsonBodyLimit(maxInlineBody, FunctionsErrors.SourceTooLarge)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildLimitReached,
                FunctionsErrors.SourceInvalid, FunctionsErrors.SourceTooLarge, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("deploy_function", "Deploy a function from files", DeployTool);

        var deployments = functions.MapGroup("/{function}/deployments");
        deployments.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_deployment.create")
            .WithSummary("Make a deployment from a succeeded build of the function, active by default.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.BuildNotFound,
                FunctionsErrors.BuildNotSucceeded, FunctionsErrors.DeploymentExists, FunctionsErrors.DeploymentLimitReached, AccessErrors.AgentApprovalRequired,
                AccessErrors.CsrfFailed);

        deployments.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_deployment.list")
            .WithSummary("List a function's deployments, newest first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound)
            .McpTool("list_function_deployments", "List function deployments", ListTool);

        deployments.MapGet("/{deployment}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_deployment.get")
            .WithSummary("Get one deployment of a function.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.DeploymentNotFound);

        deployments.MapPost("/{deployment}/activate", ActivateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function_deployment.activate")
            .WithSummary("Make a deployment the function's active one: its next call runs it, with no rebuild.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.DeploymentNotFound,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("activate_function_deployment", "Activate a function deployment", ActivateTool);

        deployments.MapDelete("/{deployment}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("function_deployment.delete")
            .WithSummary("Delete an inactive deployment with its build, log and image.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.DeploymentNotFound,
                FunctionsErrors.DeploymentActive, AccessErrors.CsrfFailed);
    }

    private static ProblemResult NotFound(string deployment) =>
        FunctionsErrors.DeploymentNotFound.Problem($"The function has no deployment '{deployment}'.");

    private static async Task<Results<Created<FunctionBuild>, ProblemResult>> DeployAsync(
        [FromRoute(Name = "function")] string name,
        DeployRequest request,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        RuntimeImages images,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("A deploy changes the code a function runs");
        }

        var settings = options.Value.Builds;
        var projectId = FunctionsSql.ProjectOf(tenant);
        if (request.Files is not { Count: >= 1 and <= InlineSource.MaxFiles } list)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "files", "invalid_value", $"files holds 1 to {InlineSource.MaxFiles} files."));
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            if (await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false) is null)
            {
                return FunctionEndpoints.NotFound(name);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var files = new List<InlineFile>(list.Count);
        try
        {
            for (var i = 0; i < list.Count; i++)
            {
                var file = list[i];
                files.Add(InlineSource.Decode(i, file?.Path, file?.Content, file?.Encoding, file?.Executable ?? false));
            }
        }
        catch (SourceRefusedException refused)
        {
            return FunctionsErrors.SourceInvalid.Problem($"The files break a rule: {refused.Message}.");
        }

        var (tempPath, tempStream) = sources.CreateTemp();
        var handedOff = false;
        try
        {
            PackedSource packed;
            await using (tempStream.ConfigureAwait(false))
            {
                try
                {
                    packed = await InlineSource.PackAsync(files, tempStream, settings.MaxSourceBytes, settings.MaxSourceEntries, cancellationToken).ConfigureAwait(false);
                }
                catch (SourceRefusedException refused)
                {
                    return FunctionsErrors.SourceInvalid.Problem($"The files break a rule: {refused.Message}.");
                }
                catch (SourceTooLargeException)
                {
                    return FunctionsErrors.SourceTooLarge.Problem(
                        $"The files written as a tar are larger than Functions:Builds:MaxSourceMb ({settings.MaxSourceMb} MiB).");
                }
            }

            handedOff = true;
            return await BuildEndpoints.QueueBuildAsync(new BuildQueue(db, tenant, projects, outbox, audit, queue, dryRun, sources, images, options, time), name,
                tempPath, packed, deploy: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!handedOff)
            {
                SourceFiles.TryDelete(tempPath);
            }
        }
    }

    private static async Task<Results<Created<FunctionDeployment>, ProblemResult>> CreateAsync(
        [FromRoute(Name = "function")] string name,
        CreateDeploymentRequest request,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        FunctionsMetrics metrics,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (request.Activate != false && InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("An activating deployment changes the code a function runs");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);

        // Spec 0092, AC-18: asked before the transaction.
        var imageGone = request.Activate != false && BuildId.TryParse(request.Build, null, out var asked)
            && await executor.IsImageGoneAsync(projectId.ToString(), asked.ToString(), cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        // FOR SHARE waits for a build delete in flight, which then leaves nothing to find.
        if (!BuildId.TryParse(request.Build, null, out var buildId)
            || await BuildStore.FindAsync(connection, raw, projectId, buildId, function.Id, cancellationToken, "FOR SHARE").ConfigureAwait(false) is not { } build)
        {
            return FunctionsErrors.BuildNotFound.Problem("The function has no build with this ID.");
        }

        if (build.Status != BuildStatus.Succeeded || build.ImageId is null)
        {
            return FunctionsErrors.BuildNotSucceeded.Problem($"The build {build.Id} is {build.Status}; only a succeeded build can be deployed.");
        }

        if (build.DeploymentId is { } existing)
        {
            return FunctionsErrors.DeploymentExists.Problem($"The build {build.Id} already has a deployment.", $"Activate the deployment {existing} instead.");
        }

        var max = options.Value.Deployments.MaxPerFunction;
        if (await DeploymentStore.CountAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false) >= max)
        {
            return FunctionsErrors.DeploymentLimitReached.Problem(
                $"The function already holds {max} deployments, the most this instance allows (Functions:Deployments:MaxPerFunction).");
        }

        var deployment = await DeploymentStore.CreateAsync(new DeploymentWriters(outbox, audit), connection, raw, tenant.OrganizationId, function.Name, build,
            request.Activate ?? true, now, cancellationToken).ConfigureAwait(false);
        if (imageGone)
        {
            await ImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, build.Id, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (deployment.Active && !dryRun.Active)
        {
            metrics.DeploymentActivated();
        }

        return ApiResults.Created($"/v1/functions/{function.Name}/deployments/{deployment.Id}", deployment.ToWire(function.Name));
    }

    private static async Task<Results<Ok<Page<FunctionDeployment>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "function")] string name,
        PageRequest page,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? afterTime = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !keys[0].TryGetDateTimeOffset(out var at)
                || keys[1].ValueKind != JsonValueKind.String || !DeploymentId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterTime = at;
            afterId = id.Value;
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return FunctionEndpoints.NotFound(name);
        }

        var rows = await DeploymentStore.ListAsync(connection, raw, function.Id, afterTime, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(function.Name))], d => [d.CreatedAt, d.Id]));
    }

    private static async Task<Results<Ok<FunctionDeployment>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "deployment")] string deployment,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, deployment, "", cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return problem ?? (Results<Ok<FunctionDeployment>, ProblemResult>)TypedResults.Ok(row!.ToWire(function!.Name));
    }

    private static async Task<Results<Ok<FunctionDeployment>, ProblemResult>> ActivateAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "deployment")] string deployment,
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        FunctionsMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("Activating a deployment changes the code a function runs");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        var imageGone = await IsImageGoneAsync(db, executor, projectId, name, deployment, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, deployment, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (row!.Active)
        {
            // Nothing changes: no event, no audit row, and the answer is the deployment as it is. Only an image that is gone is built again.
            if (imageGone)
            {
                await ImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, row.BuildId, now, cancellationToken).ConfigureAwait(false);
            }

            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(row.ToWire(function!.Name));
        }

        var active = await DeploymentStore.ActivateAsync(new DeploymentWriters(outbox, audit), connection, raw, tenant.OrganizationId, function!.Name, row, now,
            cancellationToken).ConfigureAwait(false);
        if (imageGone)
        {
            await ImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, row.BuildId, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.DeploymentActivated();
        }

        return TypedResults.Ok(active.ToWire(function.Name));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "deployment")] string deployment,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var (function, row, problem) = await FindAsync(connection, raw, projectId, name, deployment, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (row!.Active)
        {
            return FunctionsErrors.DeploymentActive.Problem($"The deployment {row.Id} is the function's active one.",
                "Activate another deployment first, then delete this one.");
        }

        var build = await BuildStore.FindAsync(connection, raw, projectId, row.BuildId, function!.Id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        await using (var delete = FunctionsSql.Command("DELETE FROM functions.deployments WHERE id = $1", connection, raw, FunctionsSql.Uuid(row.Id.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delete = FunctionsSql.Command("""
            DELETE FROM functions.builds b WHERE b.id = $1 AND NOT EXISTS (SELECT 1 FROM functions.deployments d WHERE d.build_id = b.id)
            """, connection, raw, FunctionsSql.Uuid(row.BuildId.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await queue.EnqueueAsync(connection, raw, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [row.BuildId]),
            new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + FunctionsJobs.ImageRemovalDelay },
            cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, raw, FunctionDeploymentChanged.Deleted, tenant.OrganizationId, projectId, null,
            new FunctionDeploymentChanged(row.Id, function.Id, function.Name, row.BuildId, row.Runtime, false), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionDeploymentChanged.DeletedType, "function_deployment", row.Id.ToString(),
            AuditDiff.Of([("function", function.Name), ("build_id", row.BuildId.ToString()), ("active", false)], null), tenant.OrganizationId, projectId, now),
            cancellationToken).ConfigureAwait(false);
        if (build is not null)
        {
            await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Deleted, tenant.OrganizationId, build, function.Name, build.Status, now,
                cancellationToken).ConfigureAwait(false);
        }

        if (dryRun.Active)
        {
            dryRun.RecordFile(sources.PathOf(projectId, row.BuildId), "delete");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            sources.Delete(projectId, row.BuildId);
        }

        return ApiResults.NoContent();
    }

    // Spec 0092, AC-18: whether the deployment to activate has lost its image. Read first, so the executor is asked outside any transaction.
    private static async Task<bool> IsImageGoneAsync(FunctionsDbContext db, IExecutorClient executor, ProjectId projectId, string name, string deployment,
        CancellationToken cancellationToken)
    {
        DeploymentRow? row;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            (_, row, _) = await FindAsync(connection, raw, projectId, name, deployment, "", cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return row is not null && await executor.IsImageGoneAsync(projectId.ToString(), row.BuildId.ToString(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The function and its deployment, or the problem that answers. With <c>FOR UPDATE</c> the function's row is locked
    /// first, then the deployment is read, so it is read again after any change that held the lock.
    /// </summary>
    private static async Task<(FunctionRow? Function, DeploymentRow? Deployment, ProblemResult? Problem)> FindAsync(NpgsqlConnection connection,
        NpgsqlTransaction raw, ProjectId projectId, string name, string deployment, string lockClause, CancellationToken cancellationToken)
    {
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, lockClause).ConfigureAwait(false);
        if (function is null)
        {
            return (null, null, FunctionEndpoints.NotFound(name));
        }

        if (!DeploymentId.TryParse(deployment, null, out var id))
        {
            return (function, null, NotFound(deployment));
        }

        var row = await DeploymentStore.FindAsync(connection, raw, function.Id, id, cancellationToken).ConfigureAwait(false);
        return row is null ? (function, null, NotFound(deployment)) : (function, row, null);
    }
}
