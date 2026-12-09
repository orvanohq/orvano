using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Changes;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Rows;

/// <summary>One operation of the Rows API: its name, the query parameters it takes, and the change it makes, if any.</summary>
internal sealed record RowOperation(string Name, IReadOnlyList<string> Query, RowAction Action)
{
    public static readonly RowOperation List = new("list", ["filter", "sort", "select", "limit", "cursor"], RowAction.Read);
    public static readonly RowOperation Count = new("count", ["filter"], RowAction.Read);
    public static readonly RowOperation Get = new("get", ["select"], RowAction.Read);
    public static readonly RowOperation Create = new("create", ["select"], RowAction.Create);
    public static readonly RowOperation CreateMany = new("create_many", ["select"], RowAction.Create);
    public static readonly RowOperation Update = new("update", ["select"], RowAction.Update);
    public static readonly RowOperation Delete = new("delete", [], RowAction.Delete);
}

/// <summary>A request's table and engine context, handed to the operation's work.</summary>
internal sealed record RowCall(RowContext Context, RowTable Table, HttpContext Http);

/// <summary>
/// Runs one Rows API request in the order of checks of spec 0032: the table name, the caller's transaction (spec 0030),
/// the schema version, the table, the closed table and impossible write checks for a caller under rules, the query
/// parameters, then the operation's own parsing and statements, the commit (a rollback in a dry run), the metrics, and
/// Postgres refusals mapped to problems.
/// </summary>
internal sealed partial class RowRequests(
    ICallerDatabase database,
    ITenantContext tenant,
    IHttpContextAccessor http,
    SchemaCache cache,
    TimeProvider time,
    DatabaseMetrics metrics,
    ILogger<RowRequests> logger)
{
    public async Task<T> RunAsync<T>(RowOperation operation, string tableName, Func<RowCall, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(work);
        var context = http.HttpContext ?? throw new InvalidOperationException("The Rows API runs only in a request.");
        var started = Stopwatch.GetTimestamp();
        var access = "rules";
        var outcome = "error";
        try
        {
            if (!SqlText.IsName(tableName) || OperationValidator.IsReservedTable(tableName))
            {
                throw RowErrors.TableNotFound(tableName);
            }

            var caller = database.Caller;
            access = caller.Bypass ? "bypass" : "rules";
            var guest = context.Features.Get<AnonymousProject>();
            var project = tenant.ProjectId ?? guest?.ProjectId ?? throw new InvalidOperationException("The request has no project.");
            var organization = tenant.OrganizationId ?? guest?.OrganizationId;

            TenantTransaction transaction;
            try
            {
                transaction = await database.BeginAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectNotProvisionedException)
            {
                throw new ApiException(ProjectErrors.ProjectNotFound, "The project's database is not ready.");
            }

            await using (transaction)
            {
                var schema = await cache.ReadAsync(transaction, project, cancellationToken).ConfigureAwait(false);
                var table = schema.Find(tableName) ?? throw RowErrors.TableNotFound(tableName);
                if (TableAccess.IsClosed(table.Rules, caller))
                {
                    throw RowErrors.TableNotFound(tableName);
                }

                if (operation.Action != RowAction.Read && !TableAccess.CanEver(table.Rules, caller, operation.Action))
                {
                    throw new ApiException(DatabaseErrors.PermissionDenied, $"The rules of {table.Name} do not let you {ActionName(operation.Action)} its rows.");
                }

                CheckQuery(context.Request.Query, operation);
                var rowContext = new RowContext(transaction, caller, project, organization, schema, time.GetUtcNow());
                T result;
                try
                {
                    result = await work(new RowCall(rowContext, table, context)).ConfigureAwait(false);
                }
                catch (PostgresException exception)
                {
                    var mapped = RowErrors.Map(exception, schema, table, operation.Action == RowAction.Delete, logger);
                    if (mapped?.Definition == DatabaseErrors.QueryTimeout)
                    {
                        TimedOut(logger, project.ToString(), table.Name, operation.Name);
                    }

                    throw mapped ?? throw new InvalidOperationException($"Postgres refused a rows statement with {exception.SqlState}.", exception);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                outcome = "ok";
                return result;
            }
        }
        catch (ApiException exception)
        {
            outcome = exception.Definition.Status switch
            {
                404 => "not_found",
                403 => "denied",
                400 or 422 => "invalid",
                409 => "conflict",
                503 => "timeout",
                _ => "error",
            };
            throw;
        }
        finally
        {
            metrics.RowRequest(operation.Name, access, outcome, Stopwatch.GetElapsedTime(started));
        }
    }

    /// <summary>The selection a request asks for: its <c>select</c>, or every column.</summary>
    public static Selection SelectionOf(RowSchema schema, RowTable table, string? select)
    {
        if (select is null)
        {
            return Selection.All(table);
        }

        var failures = new QueryFailures();
        var selection = RowQuery.CheckSelect(schema, table, RowQuery.ParseSelect(select), failures);
        failures.ThrowIfAny();
        return selection;
    }

    /// <summary>A row ID from the path: a UUID in any case, else the row is not found (no SQL runs).</summary>
    public static Guid RowIdOf(RowTable table, string rowId) =>
        Guid.TryParseExact(rowId, "D", out var id) ? id : throw RowErrors.RowNotFound(table.Name);

    // Unknown parameters are refused (a PostgREST habit like ?title=eq.x would otherwise answer every row), and filter,
    // sort and select come exactly once and not empty. limit and cursor are PageRequest's.
    private static void CheckQuery(IQueryCollection query, RowOperation operation)
    {
        var errors = new List<FieldError>();
        foreach (var (name, values) in query)
        {
            if (!operation.Query.Contains(name, StringComparer.Ordinal))
            {
                errors.Add(new FieldError("query", name.Length <= 63 ? name : name[..63], "unknown_field",
                    operation.Query.Count == 0 ? "This endpoint takes no query parameter." : $"This endpoint takes only {string.Join(", ", operation.Query)}."));
                continue;
            }

            if (name is "filter" or "sort" or "select" && (values.Count != 1 || string.IsNullOrEmpty(values[0])))
            {
                errors.Add(new FieldError("query", name, "invalid_value", $"Send {name} once, not empty."));
            }
        }

        if (errors.Count > 0)
        {
            throw RowErrors.Validation(errors);
        }
    }

    private static string ActionName(RowAction action) => action switch
    {
        RowAction.Create => "create",
        RowAction.Update => "update",
        _ => "delete",
    };

    [LoggerMessage(EventId = 3202, Level = LogLevel.Warning, Message = "A rows statement passed its time limit: project {Project}, table {Table}, operation {Operation}")]
    private static partial void TimedOut(ILogger logger, string project, string table, string operation);
}
