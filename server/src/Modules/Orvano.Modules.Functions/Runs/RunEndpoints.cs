using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Functions.Runs;

/// <summary>The run endpoints (spec 0062, AC-14): <c>function_run.list</c> and <c>function_run.get</c>, management, viewer and up.</summary>
internal static class RunEndpoints
{
    /// <summary>The outcomes a run may end with (AC-11).</summary>
    public static readonly string[] Outcomes =
        [
            "ok", "timeout", "out_of_memory", "crashed", "start_failed", "response_too_large", "bad_answer", "busy", "unavailable", "failed", "canceled",
            "not_deployed", "secrets_unavailable", "depth_exceeded",
        ];

    private const string ListTool = """
        List a function's runs, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Each run is one call that reached the executor, or a trigger's try refused before it: its run_id, trigger (http, call, event or cron) and trigger_id, caller_type, method, outcome (ok, timeout, out_of_memory, crashed, start_failed, response_too_large, bad_answer, busy, unavailable, failed or canceled, or for a trigger's try not_deployed, secrets_unavailable or depth_exceeded), the function's status for ok, duration_ms, cold_start and started_at. Filter with outcome. Read one run's log lines with get_function_logs.
        """;

    private const string LogsTool = """
        Read one run of a function with the log lines the function wrote during that call: each line's at, stream (stdout or stderr), level (debug, info, warn or error), message and, for a JSON line with a message, its other fields. Secret values, the function key and the caller's token are replaced by [redacted]. logs_dropped counts lines past the caps; logs_complete says every line was kept.
        """;

    public static void Map(RouteGroupBuilder functions)
    {
        functions.MapGet("/{function}/runs", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_run.list")
            .WithSummary("List a function's runs, newest first, without their logs. Filter by outcome.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound)
            .McpTool("list_function_runs", "List function runs", ListTool);

        functions.MapGet("/{function}/runs/{run}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_run.get")
            .WithSummary("Get one run of a function with its log lines.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, FunctionsErrors.FunctionNotFound, FunctionsErrors.RunNotFound)
            .McpTool("get_function_logs", "Read a function run's logs", LogsTool);
    }

    private static async Task<Results<Ok<Page<FunctionRun>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "function")] string name,
        [FromQuery(Name = "outcome")] string? outcome,
        PageRequest page,
        FunctionsDbContext db,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (outcome is not null && !Outcomes.Contains(outcome, StringComparer.Ordinal))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "outcome", "invalid_value", $"outcome is one of {string.Join(", ", Outcomes)}."));
        }

        DateTimeOffset? afterTime = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !keys[0].TryGetDateTimeOffset(out var at)
                || keys[1].ValueKind != JsonValueKind.String || !RunId.TryParse(keys[1].GetString(), null, out var id))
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

        var rows = await RunStore.ListAsync(connection, raw, function.Id, outcome, afterTime, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage(rows, r => [r.StartedAt, r.Id]));
    }

    private static async Task<Results<Ok<FunctionRunDetail>, ProblemResult>> GetAsync(
        [FromRoute(Name = "function")] string name,
        [FromRoute(Name = "run")] RunId runId,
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

        var run = await RunStore.GetAsync(connection, raw, function.Id, runId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return run is null
            ? FunctionsErrors.RunNotFound.Problem($"The function '{function.Name}' has no run {runId}.")
            : TypedResults.Ok(run);
    }
}
