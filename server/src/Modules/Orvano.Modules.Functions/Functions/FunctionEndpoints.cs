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
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Functions.Functions;

/// <summary>A new function.</summary>
internal sealed class CreateFunctionRequest
{
    /// <summary>1 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit. It never changes.</summary>
    [Required]
    public string? Name { get; init; }

    /// <summary>A runtime ID from <c>GET /v1/function_runtimes</c>: node22, dart3 or dotnet10.</summary>
    [Required]
    public string? Runtime { get; init; }
}

/// <summary>A change to a function: only its runtime can change. Images already built keep theirs.</summary>
internal sealed class UpdateFunctionRequest
{
    /// <summary>The runtime the next build uses: node22, dart3 or dotnet10.</summary>
    public Optional<string?> Runtime { get; init; }
}

/// <summary>The <c>/v1/functions</c> endpoints (spec 0055, AC-5), all <c>management</c> in the caller's project.</summary>
internal static class FunctionEndpoints
{
    private const string ListTool = """
        List the project's functions, ordered by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). Each shows its ID, name, runtime (node22, dart3 or dotnet10) and its latest build's ID, status and time, or null when it was never built.
        """;

    private const string CreateTool = """
        Create a function in the project: name is 1 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit, unique in the project; runtime is node22 (a default export (request: Request) => Response), dart3 (a top level handle(HttpRequest request) in lib/main.dart) or dotnet10 (a public static class Function with public static Task<IResult> HandleAsync(HttpContext context)). It has no build yet: upload its folder with orvano functions build, then read the build's log with get_function_build_logs.
        """;

    public static void Map(RouteGroupBuilder functions)
    {
        functions.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function.create")
            .WithSummary("Create a function with a name and a runtime. It has no build until you upload its source.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.NameTaken, FunctionsErrors.LimitReached,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("create_function", "Create a function", CreateTool);

        functions.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function.list")
            .WithSummary("List the project's functions, ordered by name, each with its latest build.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_functions", "List functions", ListTool);

        functions.MapGet("/{function}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function.get")
            .WithSummary("Get one of the project's functions by name, with its latest build.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound);

        functions.MapPatch("/{function}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function.update")
            .WithSummary("Change a function's runtime. The next build uses it; images already built keep theirs. Its name never changes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, AccessErrors.AgentApprovalRequired,
                AccessErrors.CsrfFailed);

        functions.MapDelete("/{function}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("function.delete")
            .WithSummary("Delete a function with every build, log and image it has. A running build stops.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, AccessErrors.CsrfFailed);
    }

    public static ProblemResult NotFound(string name) =>
        FunctionsErrors.FunctionNotFound.Problem($"The project has no function named '{name}'.");

    private static async Task<Results<Created<FunctionInfo>, ProblemResult>> CreateAsync(
        CreateFunctionRequest request,
        FunctionsDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (!FunctionName.IsValid(request.Name))
        {
            errors.Add(new FieldError("body", "name", "invalid_format",
                "name is 1 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit."));
        }

        if (FunctionRuntimes.Find(request.Runtime) is null)
        {
            errors.Add(RuntimeError());
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var function = new FunctionRow(FunctionId.New(), projectId, request.Name!, request.Runtime!, now, now, null);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await FunctionsSql.LockFunctionsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var limit = options.Value.MaxPerProject;
        await using (var count = FunctionsSql.Command("SELECT count(*) FROM functions.functions WHERE project_id = $1", connection, raw, FunctionsSql.Uuid(projectId.Value)))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L) >= limit)
            {
                return FunctionsErrors.LimitReached.Problem($"The project already holds {limit} functions, the most this instance allows (Functions:MaxPerProject).");
            }
        }

        try
        {
            await using var savepoint = FunctionsSql.Command("SAVEPOINT function_insert", connection, raw);
            await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using var insert = FunctionsSql.Command("""
                INSERT INTO functions.functions (id, project_id, name, runtime, created_at, updated_at) VALUES ($1, $2, $3, $4, $5, $5)
                """, connection, raw, FunctionsSql.Uuid(function.Id.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(function.Name),
                FunctionsSql.Text(function.Runtime), FunctionsSql.Time(now));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (FunctionsSql.IsUniqueViolation(exception, FunctionStore.NameIndex))
        {
            return FunctionsErrors.NameTaken.Problem($"The project already has a function named '{function.Name}'.");
        }

        await outbox.WriteAsync(connection, raw, FunctionChanged.Created, tenant.OrganizationId, projectId, null,
            new FunctionChanged(function.Id, function.Name, function.Runtime), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionChanged.CreatedType, "function", function.Id.ToString(),
            AuditDiff.Of(null, function.Fields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.Created($"/v1/functions/{function.Name}", function.ToWire());
    }

    private static async Task<Ok<Page<FunctionInfo>>> ListAsync(PageRequest page, FunctionsDbContext db, ITenantContext tenant, CancellationToken cancellationToken)
    {
        string? afterName = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || keys[1].ValueKind != JsonValueKind.String
                || !FunctionId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterName = keys[0].GetString();
            afterId = id.Value;
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var rows = await FunctionStore.ListAsync(connection, raw, projectId, afterName, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire())], f => [f.Name, f.Id]));
    }

    private static async Task<Results<Ok<FunctionInfo>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return function is null ? NotFound(name) : TypedResults.Ok(function.ToWire());
    }

    private static async Task<Results<Ok<FunctionInfo>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "function")] string name,
        UpdateFunctionRequest request,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (request.Runtime.HasValue && FunctionRuntimes.Find(request.Runtime.Value) is null)
        {
            return PlatformErrors.ValidationFailed.Problem(RuntimeError());
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (function is null)
        {
            return NotFound(name);
        }

        if (!request.Runtime.HasValue || request.Runtime.Value == function.Runtime)
        {
            // Nothing changes: no event, no audit row, and the answer is the function as it is.
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(function.ToWire());
        }

        var updated = function with { Runtime = request.Runtime.Value!, UpdatedAt = now };
        await using (var update = FunctionsSql.Command("UPDATE functions.functions SET runtime = $2, updated_at = $3 WHERE id = $1", connection, raw,
            FunctionsSql.Uuid(function.Id.Value), FunctionsSql.Text(updated.Runtime), FunctionsSql.Time(now)))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, raw, FunctionChanged.Updated, tenant.OrganizationId, projectId, null,
            new FunctionChanged(updated.Id, updated.Name, updated.Runtime), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionChanged.UpdatedType, "function", updated.Id.ToString(),
            AuditDiff.Of([("runtime", function.Runtime)], [("runtime", updated.Runtime)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(updated.ToWire());
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        SourceFiles sources,
        BuildLogSignals signals,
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
            return NotFound(name);
        }

        // The builds are locked before they go, so a job's batch either lands first or finds its build gone.
        var builds = new List<(BuildId Id, bool Active)>();
        await using (var read = FunctionsSql.Command("SELECT id, status FROM functions.builds WHERE function_id = $1 ORDER BY id FOR UPDATE", connection, raw,
            FunctionsSql.Uuid(function.Id.Value)))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                builds.Add((BuildId.From(reader.GetGuid(0)), BuildStatus.IsActive(reader.GetString(1))));
            }
        }

        await using (var delete = FunctionsSql.Command("DELETE FROM functions.functions WHERE id = $1", connection, raw, FunctionsSql.Uuid(function.Id.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (builds.Count > 0)
        {
            await queue.EnqueueAsync(connection, raw, FunctionsJobs.DeleteImages, new DeleteImages(projectId, [.. builds.Select(b => b.Id)]),
                new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + FunctionsJobs.ImageRemovalDelay },
                cancellationToken).ConfigureAwait(false);
        }

        var active = builds.Count(b => b.Active);
        await outbox.WriteAsync(connection, raw, FunctionDeleted.Definition, tenant.OrganizationId, projectId, null,
            new FunctionDeleted(function.Id, function.Name, function.Runtime, builds.Count, active), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionDeleted.Type, "function", function.Id.ToString(),
            AuditDiff.Of([.. function.Fields(), ("builds_deleted", (long)builds.Count), ("builds_active", (long)active)], null), tenant.OrganizationId, projectId, now),
            cancellationToken).ConfigureAwait(false);
        if (dryRun.Active)
        {
            foreach (var build in builds)
            {
                dryRun.RecordFile(sources.PathOf(projectId, build.Id), "delete");
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            foreach (var build in builds)
            {
                sources.Delete(projectId, build.Id);
                signals.Pulse(build.Id);
            }
        }

        return ApiResults.NoContent();
    }

    private static FieldError RuntimeError() =>
        new("body", "runtime", "invalid_value", $"runtime is one of {string.Join(", ", FunctionRuntimes.All.Select(r => r.Id))}.");
}
