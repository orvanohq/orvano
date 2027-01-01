using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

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
/// Runs one Rows API request in the order of checks of spec 0032, after the database resolves (spec 0094, AC-11): the
/// table name, the caller's transaction (spec 0030) on that database,
/// the schema version, the table, the closed table and impossible write checks for a caller under rules, the query
/// parameters, then the operation's own parsing and statements, the commit (a rollback in a dry run), the metrics, and
/// Postgres refusals mapped to problems.
/// </summary>
internal sealed partial class RowRequests(
    ICallerDatabase database,
    ITenantContext tenant,
    IHttpContextAccessor http,
    SchemaCache cache,
    DatabaseDirectory databases,
    TimeProvider time,
    DatabaseMetrics metrics,
    IOptions<ApiOptions> api,
    ILogger<RowRequests> logger)
{
    /// <summary>The limit on a request's JSON body.</summary>
    public long MaxBodyBytes => api.Value.MaxJsonBodyBytes;

    public async Task<T> RunAsync<T>(RowOperation operation, string databaseName, string tableName, Func<RowCall, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(work);
        var context = http.HttpContext ?? throw new InvalidOperationException("The Rows API runs only in a request.");
        var started = Stopwatch.GetTimestamp();
        var access = "rules";
        var outcome = "error";
        try
        {
            var target = await ResolveAsync(databaseName, cancellationToken).ConfigureAwait(false);
            if (!IsTableName(tableName))
            {
                throw RowErrors.TableNotFound(tableName);
            }

            var caller = database.Caller;
            access = caller.Bypass ? "bypass" : "rules";
            var (transaction, organization) = await BeginAsync(target, cancellationToken).ConfigureAwait(false);
            await using (transaction)
            {
                var schema = await cache.ReadAsync(transaction, target, cancellationToken).ConfigureAwait(false);
                var table = TableFor(schema, tableName, caller);
                if (operation.Action != RowAction.Read)
                {
                    CheckCanEver(table, caller, operation.Action);
                }

                CheckQuery(context.Request.Query, operation);
                var rowContext = new RowContext(transaction, caller, target, organization, schema, time.GetUtcNow());
                T result;
                try
                {
                    result = await work(new RowCall(rowContext, table, context)).ConfigureAwait(false);
                }
                catch (PostgresException exception)
                {
                    var mapped = await RefusalAsync(target, exception, schema, table, operation.Action == RowAction.Delete, logger, cancellationToken).ConfigureAwait(false);
                    if (mapped?.Definition == DatabaseErrors.QueryTimeout)
                    {
                        TimedOut(logger, target.Project.ToString(), table.Name, operation.Name);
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
            outcome = OutcomeOf(exception.Definition.Status);
            throw;
        }
        finally
        {
            metrics.RowRequest(operation.Name, access, outcome, Stopwatch.GetElapsedTime(started));
        }
    }

    /// <summary>The metric outcome of an answered status: <c>not_found</c>, <c>denied</c>, <c>invalid</c>, <c>conflict</c>, <c>timeout</c> or <c>error</c>.</summary>
    public static string OutcomeOf(int status) => status switch
    {
        404 => "not_found",
        403 => "denied",
        400 or 422 => "invalid",
        409 => "conflict",
        503 => "timeout",
        _ => "error",
    };

    /// <summary>The caller's access (spec 0030): bypass or rules, and who it is.</summary>
    public PermissionCaller Caller => database.Caller;

    /// <summary>Whether a table name can name a table at all: the name rule, and not a reserved name (spec 0028).</summary>
    public static bool IsTableName(string name) => SqlText.IsName(name) && !OperationValidator.IsReservedTable(name);

    /// <summary>The request's project: the caller's, or a guest's (spec 0032).</summary>
    public ProjectId Project
    {
        get
        {
            var context = http.HttpContext ?? throw new InvalidOperationException("The Rows API runs only in a request.");
            return tenant.ProjectId ?? context.Features.Get<AnonymousProject>()?.ProjectId ?? throw new InvalidOperationException("The request has no project.");
        }
    }

    /// <summary>
    /// The database a path names, in the request's project (spec 0094, AC-11): <c>default</c> with no read, another name
    /// with one read under the project wall, or <c>404</c> <c>db.database_not_found</c>.
    /// </summary>
    public Task<TargetDatabase> ResolveAsync(string databaseName, CancellationToken cancellationToken) =>
        databases.ResolveAsync(Project, databaseName, cancellationToken);

    /// <summary>
    /// <see cref="RowErrors.Map"/> for a statement on <paramref name="target"/>. Postgres answers the same "no such table"
    /// for a dropped table and for a schema dropped with its database, so that refusal looks the database up again: one
    /// deleted under the request answers <c>404</c> <c>db.database_not_found</c> (spec 0094, AC-11).
    /// </summary>
    public async Task<ApiException?> RefusalAsync(TargetDatabase target, PostgresException exception, RowSchema schema, RowTable table, bool delete, ILogger log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(exception);
        var mapped = RowErrors.Map(exception, schema, table, delete, log);
        return exception.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName
            && await databases.IsGoneAsync(target, cancellationToken).ConfigureAwait(false)
                ? DatabaseDirectory.NotFound(target.Name)
                : mapped;
    }

    /// <summary>
    /// Opens the request's one tenant transaction for its caller (spec 0030) on <paramref name="target"/> and names its
    /// organization. A project being deleted answers <c>404</c> <c>project.not_found</c>.
    /// </summary>
    public async Task<(TenantTransaction Transaction, OrganizationId? Organization)> BeginAsync(TargetDatabase target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var context = http.HttpContext ?? throw new InvalidOperationException("The Rows API runs only in a request.");
        var guest = context.Features.Get<AnonymousProject>();
        var organization = tenant.OrganizationId ?? guest?.OrganizationId;
        try
        {
            return (await database.BeginAsync(target.Id, cancellationToken).ConfigureAwait(false), organization);
        }
        catch (ProjectNotProvisionedException)
        {
            throw new ApiException(ProjectErrors.ProjectNotFound, "The project's database is not ready.");
        }
    }

    /// <summary>The database's schema document, read by version in the transaction (<see cref="SchemaCache"/>).</summary>
    public Task<RowSchema> SchemaAsync(TenantTransaction transaction, TargetDatabase target, CancellationToken cancellationToken) =>
        cache.ReadAsync(transaction, target, cancellationToken);

    /// <summary>The table, or <c>db.table_not_found</c> when it does not exist or is closed to a caller under rules (spec 0032, AC-25).</summary>
    public static RowTable TableFor(RowSchema schema, string name, PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var table = schema.Find(name) ?? throw RowErrors.TableNotFound(name);
        return TableAccess.IsClosed(table.Rules, caller) ? throw RowErrors.TableNotFound(name) : table;
    }

    /// <summary>Throws <c>db.permission_denied</c> when the table's rules can never let the caller make this change (spec 0032, AC-25).</summary>
    public static void CheckCanEver(RowTable table, PermissionCaller caller, RowAction action)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!TableAccess.CanEver(table.Rules, caller, action))
        {
            throw new ApiException(DatabaseErrors.PermissionDenied, $"The rules of {table.Name} do not let you {ActionName(action)} its rows.");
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
