using System.ComponentModel;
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
using Orvano.Infrastructure.Core;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Sql;

/// <summary>
/// <c>POST /v1/db/{database}/sql</c> (spec 0039, AC-6; spec 0094): one read only query on the database's own SQL login,
/// which reads only that database's tables, for developers and admins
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
            .WithSummary("Run one read only query (SELECT, WITH, VALUES or TABLE) on one database's tables and get its rows as text. It runs on a login that can only read, in a read only transaction with a statement timeout, and every run is written to the audit log.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, AccessErrors.CsrfFailed,
                DatabaseErrors.SqlNotAQuery, DatabaseErrors.SqlReadOnly, DatabaseErrors.SqlTimeout, DatabaseErrors.SqlFailed,
                DatabaseErrors.SqlBusy, DatabaseErrors.SqlUnavailable);
    }

    private static async Task<Results<Ok<DbSqlResult>, ProblemResult>> RunAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        DbSqlRequest request,
        DatabaseDirectory databases,
        HttpContext context,
        ITenantContext tenant,
        SqlRunner runner,
        NpgsqlDataSource dataSource,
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
        var target = await databases.ResolveAsync(projectId, databaseName, aborted).ConfigureAwait(false);
        var run = await runner.RunAsync(projectId, target.Id, request.Sql, request.MaxRows ?? SqlRunner.DefaultMaxRows, dryRun.Active, aborted).ConfigureAwait(false);

        if (run.Audited && !dryRun.Active)
        {
            await SqlAudit.WriteAsync(dataSource, audit, tenant, projectId, target.Name, request.Sql, run, time.GetUtcNow()).ConfigureAwait(false);
        }

        if (run.Outcome == SqlOutcome.Cancelled)
        {
            // The caller went away: nothing is sent.
            throw new OperationCanceledException(aborted);
        }

        // A database deleted under the query takes its tables and its login along, so the refusal is not the query's.
        if (run.Outcome is SqlOutcome.Failed or SqlOutcome.Unavailable && await databases.IsGoneAsync(target, aborted).ConfigureAwait(false))
        {
            throw DatabaseDirectory.NotFound(target.Name);
        }

        context.Response.Headers.CacheControl = "no-store";
        return run.Result is { } result ? TypedResults.Ok(result) : run.Problem!;
    }
}
