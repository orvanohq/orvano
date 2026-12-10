using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Sql;

/// <summary>
/// <c>POST /v1/db/sql</c> (spec 0039, AC-6): one read only query on the project's SQL login, for developers and admins
/// on the console's surface. No agent mark, no MCP tool; the idempotency key is accepted and ignored, because the
/// answer holds query results that must not be stored, and running a read again is safe.
/// </summary>
internal static class SqlEndpoints
{
    public static void Map(RouteGroupBuilder db)
    {
        db.MapPost("/sql", RunAsync)
            .RequiresRole(ApiRole.Developer)
            .IgnoresIdempotencyKey()
            .WithName("sql_query.run")
            .WithSummary("Run one read only query (SELECT, WITH, VALUES or TABLE) on the project's tables and get its rows as text. It runs on a login that can only read, in a read only transaction with a statement timeout, and every run is written to the audit log.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed,
                DatabaseErrors.SqlNotAQuery, DatabaseErrors.SqlReadOnly, DatabaseErrors.SqlTimeout, DatabaseErrors.SqlFailed,
                DatabaseErrors.SqlBusy, DatabaseErrors.SqlUnavailable);
    }

    private static async Task<Results<Ok<DbSqlResult>, ProblemResult>> RunAsync(
        DbSqlRequest request,
        HttpContext context,
        ITenantContext tenant,
        SqlRunner runner,
        NpgsqlDataSource database,
        IAuditWriter audit,
        IDryRunContext dryRun,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Sql))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "sql", "invalid_value", "sql holds only white space. Write a query."));
        }

        var projectId = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var aborted = context.RequestAborted;
        var run = await runner.RunAsync(projectId, request.Sql, request.MaxRows ?? SqlRunner.DefaultMaxRows, dryRun.Active, aborted).ConfigureAwait(false);

        if (run.Audited && !dryRun.Active)
        {
            await SqlAudit.WriteAsync(database, audit, tenant, projectId, request.Sql, run, time.GetUtcNow()).ConfigureAwait(false);
        }

        if (run.Outcome == SqlOutcome.Cancelled)
        {
            // The caller went away: nothing is sent.
            throw new OperationCanceledException(aborted);
        }

        context.Response.Headers.CacheControl = "no-store";
        return run.Result is { } result ? TypedResults.Ok(result) : run.Problem!;
    }
}
