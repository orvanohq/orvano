using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Api;

namespace Orvano.Modules.Database.Transactions;

/// <summary>
/// The server transaction endpoint (spec 0038, "API surface"): <c>POST /v1/db/{database}/transactions</c> (spec 0094),
/// <c>transaction.run</c>,
/// on the <c>server</c> surface for API keys and agent tokens with <c>database.write</c>. Other methods on the path and
/// every path below it stay the Rows API's client routes.
/// </summary>
internal static class TransactionEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapPost("/db/{database}/transactions", RunAsync)
            .WithSurface(ApiSurface.Server)
            .RequiresProject()
            .RequiresScope(ApiScopes.DatabaseWrite)
            .WithName("transaction.run")
            .WithSummary("Run up to 100 row changes on any of a database's tables in one transaction: all of them happen, or none.")
            .Accepts<DbTransactionRequest>("application/json")
            .WithErrors(
                ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.TableNotFound, DatabaseErrors.ColumnNotFound,
                DatabaseErrors.PermissionDenied, DatabaseErrors.RowNotFound, DatabaseErrors.ConditionFailed, DatabaseErrors.UniqueViolation,
                DatabaseErrors.RowReferenced, DatabaseErrors.RowLocked, DatabaseErrors.SchemaChanged, DatabaseErrors.RelationNotFound,
                DatabaseErrors.FileNotFound, DatabaseErrors.QueryTimeout)
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context).ConfigureAwait(false);
            });
    }

    private static async Task<Ok<DbTransactionResult>> RunAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        TransactionRunner runner,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await runner.RunAsync(databaseName, cancellationToken).ConfigureAwait(false));
}
