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
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire;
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

    /// <summary>How long one call may run, in milliseconds: 1000 up to the instance's highest (300000 by default). Default 15000.</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>Memory per run container in MiB: 128 up to the instance's highest (1024 by default). Default 256.</summary>
    public int? MemoryMb { get; init; }

    /// <summary>How many run containers may serve calls at once: 1 up to the instance's highest (10 by default). Default 5.</summary>
    public int? Concurrency { get; init; }

    /// <summary>
    /// Who may call it at <c>/fn/{project_id}/{name}</c> besides server keys with <c>functions.write</c> and function keys: up to 50 of
    /// <c>any</c>, <c>guests</c>, <c>users</c>, <c>user:&lt;id&gt;</c> and <c>label:&lt;label&gt;</c>. Default empty, closed.
    /// </summary>
    public IReadOnlyList<string?>? Invoke { get; init; }
}

/// <summary>A change to a function's runtime, run limits or invoke rule. Its name never changes; images already built keep their runtime.</summary>
internal sealed class UpdateFunctionRequest
{
    /// <summary>The runtime the next build uses: node22, dart3 or dotnet10.</summary>
    public Optional<string?> Runtime { get; init; }

    /// <summary>How long one call may run, in milliseconds: 1000 up to the instance's highest (300000 by default).</summary>
    public Optional<int?> TimeoutMs { get; init; }

    /// <summary>Memory per run container in MiB: 128 up to the instance's highest (1024 by default).</summary>
    public Optional<int?> MemoryMb { get; init; }

    /// <summary>How many run containers may serve calls at once: 1 up to the instance's highest (10 by default).</summary>
    public Optional<int?> Concurrency { get; init; }

    /// <summary>The whole new invoke rule (spec 0062): up to 50 of <c>any</c>, <c>guests</c>, <c>users</c>, <c>user:&lt;id&gt;</c> and <c>label:&lt;label&gt;</c>; <c>[]</c> closes it.</summary>
    public Optional<IReadOnlyList<string?>?> Invoke { get; init; }
}

/// <summary>The run limit bounds (spec 0060, AC-1), from <c>Functions:Runs</c>.</summary>
internal static class RunLimitRules
{
    /// <summary>Adds a field error for each given limit outside its bounds, or given as null.</summary>
    public static void Check(RunOptions runs, bool timeoutGiven, int? timeoutMs, bool memoryGiven, int? memoryMb, bool concurrencyGiven, int? concurrency,
        List<FieldError> errors)
    {
        Bound(errors, timeoutGiven, timeoutMs, "timeout_ms", RunOptions.MinTimeoutMs, runs.MaxTimeoutMs);
        Bound(errors, memoryGiven, memoryMb, "memory_mb", RunOptions.MinMemoryMb, runs.MaxMemoryMb);
        Bound(errors, concurrencyGiven, concurrency, "concurrency", 1, runs.MaxConcurrency);
    }

    private static void Bound(List<FieldError> errors, bool given, int? value, string field, int min, int max)
    {
        if (given && (value is null || value < min || value > max))
        {
            errors.Add(new FieldError("body", field, "out_of_range", $"{field} is from {min} to {max} on this instance."));
        }
    }
}

/// <summary>The <c>/v1/functions</c> endpoints (spec 0055, AC-5), all <c>management</c> in the caller's project.</summary>
internal static class FunctionEndpoints
{
    private const string ListTool = """
        List the project's functions, ordered by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). Each shows its ID, name, runtime (node22, dart3 or dotnet10) and its latest build's ID, status and time, or null when it was never built.
        """;

    private const string CreateTool = """
        Create a function in the project: name is 1 to 63 lowercase letters, digits and hyphens, starting and ending with a letter or digit, unique in the project; runtime is node22 (a default export (request: Request) => Response), dart3 (a top level handle(HttpRequest request) in lib/main.dart) or dotnet10 (a public static class Function with public static Task<IResult> HandleAsync(HttpContext context)). Optional limits: timeout_ms (1000 up to 300000, default 15000), memory_mb (128 up to 1024, default 256) and concurrency (1 up to 10, default 5); the instance may set lower maxima. It has no build yet: deploy it with deploy_function, then read the build's log with get_function_build_logs.
        """;

    public static void Map(RouteGroupBuilder functions)
    {
        functions.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function.create")
            .WithSummary("Create a function with a name, a runtime and optional run limits. It has no build until you upload its source.")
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
            .WithSummary("Change a function's runtime, run limits or invoke rule. The next build uses the runtime and the next call the limits and rule; images already built keep their runtime. Its name never changes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, AccessErrors.AgentApprovalRequired,
                AccessErrors.CsrfFailed);

        functions.MapDelete("/{function}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("function.delete")
            .WithSummary("Delete a function with every deployment, build, log and image it has. A running build stops.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, AccessErrors.CsrfFailed);

        functions.MapPost("/{function}/request_delete", RequestDeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.FunctionsWrite)
            .WithName("function.request_delete")
            .WithSummary("As an agent, ask a person to delete a function with every deployment, build, trigger and run. Nothing is deleted until a member approves it in the console.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, PlatformErrors.AuthForbidden,
                ApprovalErrors.LimitReached, AccessErrors.CsrfFailed)
            .McpTool("delete_function", "Ask to delete a function", DeleteTool, destructive: true);
    }

    private const string DeleteTool = """
        Ask a person to delete a function with every deployment, build, image, trigger and run record it has, for good. Nothing is deleted now: the answer is pending_approval (its id, status and expires_at), and a member approves or rejects it in the console within 24 hours. Inputs: function (its name) and reason (optional, at most 500 characters, shown to the person). The person sees whether it is live and its counts; if it goes live, changes its active deployment or gains or loses a trigger before they approve, the request is voided and you ask again. Poll list_pending_approvals to see the decision. Asking twice for the same function answers the same approval. Try it with dry_run: true.
        """;

    private static async Task<Results<Ok<DeleteRequestAnswer>, ProblemResult>> RequestDeleteAsync(
        [FromRoute(Name = "function")] string name,
        DeleteApprovalRequest request,
        FunctionsDbContext db,
        ITenantContext tenant,
        IApprovalRequests approvals,
        HttpContext http,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Spec 0067, AC-10: the body first, for any caller, as the migration apply does.
        var (reason, reasonError) = ApprovalText.Check(request.Reason, "reason");
        if (reasonError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "reason", "invalid", reasonError));
        }

        if (tenant.Actor.Type != ActorType.Agent)
        {
            return PlatformErrors.AuthForbidden.Problem("Only an agent asks for a delete. Delete it directly.");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        ApprovalRequest asked;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (function is null)
            {
                return NotFound(name);
            }

            var counts = await FunctionDeletion.CountAsync(connection, raw, function.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            asked = FunctionDeletion.RequestFor(function, counts, reason, ApprovalAgents.From(http, tenant), time.GetUtcNow());
        }

        var ticket = await approvals.RequestAsync(asked, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new DeleteRequestAnswer(new PendingApprovalBody(ticket.Id, ticket.Status, ticket.ExpiresAt)));
    }

    public static ProblemResult NotFound(string name) =>
        FunctionsErrors.FunctionNotFound.Problem($"The project has no function named '{name}'.");

    private static async Task<Results<Created<FunctionInfo>, ProblemResult>> CreateAsync(
        CreateFunctionRequest request,
        HttpContext http,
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

        var runs = options.Value.Runs;
        RunLimitRules.Check(runs, request.TimeoutMs is not null, request.TimeoutMs, request.MemoryMb is not null, request.MemoryMb, request.Concurrency is not null,
            request.Concurrency, errors);
        var invoke = request.Invoke is null ? [] : InvokeRules.Parse(request.Invoke, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (invoke!.Length > 0 && InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("Creating a function with an invoke rule opens it to callers");
        }

        var projectId = FunctionsSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var limits = new RunLimits(request.TimeoutMs ?? Math.Min(RunOptions.DefaultTimeoutMs, runs.MaxTimeoutMs), request.MemoryMb ?? runs.DefaultMemoryMb,
            request.Concurrency ?? runs.DefaultConcurrency);
        var function = new FunctionRow(FunctionId.New(), projectId, request.Name!, request.Runtime!, now, now, null, limits, null, invoke);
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
                INSERT INTO functions.functions (id, project_id, name, runtime, created_at, updated_at, timeout_ms, memory_mb, concurrency, invoke_rules)
                VALUES ($1, $2, $3, $4, $5, $5, $6, $7, $8, $9)
                """, connection, raw, FunctionsSql.Uuid(function.Id.Value), FunctionsSql.Uuid(projectId.Value), FunctionsSql.Text(function.Name),
                FunctionsSql.Text(function.Runtime), FunctionsSql.Time(now), FunctionsSql.Int(limits.TimeoutMs), FunctionsSql.Int(limits.MemoryMb),
                FunctionsSql.Int(limits.Concurrency), FunctionsSql.TextArray(invoke));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (FunctionsSql.IsUniqueViolation(exception, FunctionStore.NameIndex))
        {
            return FunctionsErrors.NameTaken.Problem($"The project already has a function named '{function.Name}'.");
        }

        await outbox.WriteAsync(connection, raw, FunctionChanged.Created, tenant.OrganizationId, projectId, null,
            function.Changed(), now, cancellationToken).ConfigureAwait(false);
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
        HttpContext http,
        FunctionsDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IOptions<FunctionsOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        if (request.Runtime.HasValue && FunctionRuntimes.Find(request.Runtime.Value) is null)
        {
            errors.Add(RuntimeError());
        }

        RunLimitRules.Check(options.Value.Runs, request.TimeoutMs.HasValue, request.TimeoutMs.Value, request.MemoryMb.HasValue, request.MemoryMb.Value,
            request.Concurrency.HasValue, request.Concurrency.Value, errors);
        var invoke = request.Invoke.HasValue ? InvokeRules.Parse(request.Invoke.Value, errors) : null;
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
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

        var old = function.Limits;
        var updated = function with
        {
            Runtime = request.Runtime.HasValue ? request.Runtime.Value! : function.Runtime,
            Limits = new RunLimits(
                request.TimeoutMs.HasValue ? request.TimeoutMs.Value!.Value : old.TimeoutMs,
                request.MemoryMb.HasValue ? request.MemoryMb.Value!.Value : old.MemoryMb,
                request.Concurrency.HasValue ? request.Concurrency.Value!.Value : old.Concurrency),
            Invoke = invoke ?? function.Invoke,
        };
        if (InvokeRules.Opens(function.Invoke, updated.Invoke) && InvokeRules.IsAgentUnderRules(tenant, http))
        {
            return InvokeRules.AdminRequired("This change opens the function to callers its invoke rule did not let in");
        }

        if (updated.Runtime == function.Runtime && updated.Limits == old && updated.Invoke.SequenceEqual(function.Invoke, StringComparer.Ordinal))
        {
            // Nothing changes: no event, no audit row, and the answer is the function as it is.
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(function.ToWire());
        }

        updated = updated with { UpdatedAt = now };
        await using (var update = FunctionsSql.Command(
            "UPDATE functions.functions SET runtime = $2, updated_at = $3, timeout_ms = $4, memory_mb = $5, concurrency = $6, invoke_rules = $7 WHERE id = $1",
            connection, raw, FunctionsSql.Uuid(function.Id.Value), FunctionsSql.Text(updated.Runtime), FunctionsSql.Time(now), FunctionsSql.Int(updated.Limits.TimeoutMs),
            FunctionsSql.Int(updated.Limits.MemoryMb), FunctionsSql.Int(updated.Limits.Concurrency), FunctionsSql.TextArray([.. updated.Invoke])))
        {
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var before = function.Fields().Skip(1).ToList();
        var after = updated.Fields().Skip(1).ToList();
        var changed = Enumerable.Range(0, before.Count).Where(i => !FieldEquals(before[i].Value, after[i].Value)).ToList();
        await outbox.WriteAsync(connection, raw, FunctionChanged.Updated, tenant.OrganizationId, projectId, null,
            updated.Changed(), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(FunctionChanged.UpdatedType, "function", updated.Id.ToString(),
            AuditDiff.Of([.. changed.Select(i => before[i])], [.. changed.Select(i => after[i])]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(updated.ToWire());
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "function")] string name,
        FunctionsDbContext db,
        ITenantContext tenant,
        FunctionDeletion deletion,
        CancellationToken cancellationToken)
    {
        var projectId = FunctionsSql.ProjectOf(tenant);
        IReadOnlyList<BuildId> builds;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            var function = await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (function is null)
            {
                return NotFound(name);
            }

            builds = await deletion.DeleteAsync(connection, raw, function, null, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        deletion.AfterCommit(builds);
        return ApiResults.NoContent();
    }

    private static bool FieldEquals(object? a, object? b) =>
        a is IReadOnlyList<string> x && b is IReadOnlyList<string> y ? x.SequenceEqual(y, StringComparer.Ordinal) : Equals(a, b);

    private static FieldError RuntimeError() =>
        new("body", "runtime", "invalid_value", $"runtime is one of {string.Join(", ", FunctionRuntimes.All.Select(r => r.Id))}.");
}
