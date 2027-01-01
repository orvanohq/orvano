using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Modules.Database.Databases;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// The Rows API's endpoints (spec 0032, "API surface"): seven definitions, each mapped twice, as a <c>client</c>
/// endpoint under <c>/v1/db/{database}/{table}</c> (guests allowed, a scope mark) and as a <c>management</c> twin under
/// <c>/v1/db/{database}/tables/{table}/rows</c> (a role mark). The pairs differ only by path, surface, name and access
/// mark. The database is a path segment (spec 0094, AC-10), resolved first by <see cref="RowRequests"/>.
/// </summary>
internal static class RowEndpoints
{
    public const int MaxCursorLength = 8 * 1024;

    private const string Json = "application/json";

    /// <summary>One endpoint definition, mapped on both surfaces.</summary>
    internal sealed record Definition(string Name, string Method, string Pattern, Delegate Handler, bool Change, string Summary, ErrorDefinition[] Errors,
        Action<RouteHandlerBuilder>? Configure = null);

    private static readonly ErrorDefinition[] ReadErrors =
    [
        ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.TableNotFound, DatabaseErrors.ColumnNotFound,
        DatabaseErrors.QueryTimeout, DatabaseErrors.SchemaChanged, DatabaseErrors.RowLocked,
    ];

    private static readonly ErrorDefinition[] WriteErrors =
    [
        ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.TableNotFound, DatabaseErrors.ColumnNotFound,
        DatabaseErrors.PermissionDenied, DatabaseErrors.UniqueViolation, DatabaseErrors.RelationNotFound, DatabaseErrors.RowLocked,
        DatabaseErrors.SchemaChanged, DatabaseErrors.QueryTimeout, DatabaseErrors.FileNotFound,
    ];

    public static IReadOnlyList<Definition> Definitions { get; } =
    [
        new("list", "GET", "", ListAsync, false,
            "List the rows of a table that you may read: filter, sort, select fields and related rows, page by cursor.",
            ReadErrors, b => b.WithCursorLimit(MaxCursorLength)),
        new("count", "GET", "/count", CountAsync, false,
            "Count the rows of a table matching a filter that you may read.",
            ReadErrors),
        new("get", "GET", "/{row_id}", GetAsync, false,
            "Get one row by its ID, shaped by select.",
            [.. ReadErrors, DatabaseErrors.RowNotFound]),
        new("create", "POST", "", CreateAsync, true,
            "Create a row. Orvano sets id, created_at, updated_at and owner_id; omitted columns take their defaults.",
            WriteErrors, b => b.Accepts<DbRow>(Json)),
        new("create_many", "POST", "/bulk", CreateManyAsync, true,
            "Create 1 to 1,000 rows in one transaction: every row is checked first, then all are inserted or none.",
            WriteErrors, b => b.Accepts<DbRowBulkInsert>(Json).WithoutLocation()),
        new("update", "PATCH", "/{row_id}", UpdateAsync, true,
            "Update a row: columns left out stay, columns sent as null are cleared.",
            [.. WriteErrors, DatabaseErrors.RowNotFound], b => b.Accepts<DbRow>(Json)),
        new("delete", "DELETE", "/{row_id}", DeleteAsync, true,
            "Delete a row. A row a restrict relation still points at cannot be deleted.",
            [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, DatabaseErrors.DatabaseNotFound, DatabaseErrors.TableNotFound, DatabaseErrors.RowNotFound,
                DatabaseErrors.PermissionDenied, DatabaseErrors.RowReferenced, DatabaseErrors.RowLocked, DatabaseErrors.SchemaChanged,
                DatabaseErrors.QueryTimeout]),
    ];

    // Spec 0035: the MCP tools' descriptions, written for a model.
    private const string QueryRowsTool = """
        Read rows of one table, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). An agent token without admin reads as a guest, so it sees only rows the table's read rule allows to guests.
        filter: conditions joined by commas, each column.op.value, with op eq, neq, gt, gte, lt, lte, contains, in.(a,b) or is_null.true; quote a value holding , ( ) or " in double quotes. Example: done.eq.false,title.contains.milk
        sort: up to 3 columns separated by commas, - before a column for descending. Example: -created_at
        select: the fields to answer, separated by commas: column names, * for all, and related rows one level deep as column(fields).
        A file column answers {id, url, expires_at}: url is a link to the file that works without a credential (a signed link until expires_at, or a public bucket's plain link), or null when the file is gone or may not be read; filter a file column by its fil_ ID.
        Use describe_schema first for the column names.
        """;

    private const string InsertRowsTool = """
        Insert 1 to 1,000 rows into one table in one transaction: every row is checked first, then all are inserted or none. Send rows as a list of objects keyed by column name; leave out id, created_at, updated_at and owner_id. A required column without a default must be sent. A file column takes a file ID (fil_...) of a file in the column's bucket that the caller may read. An agent token without admin writes as a guest, so the table's create rule must allow guests. Answers the new rows in input order. Use select to choose the answered fields.
        """;

    /// <summary>Maps the <c>client</c> endpoints under <c>/v1/db/{database}/{table}</c>.</summary>
    public static void MapClient(RouteGroupBuilder v1)
    {
        var rows = v1.MapGroup("/db/{database}/{table}").WithSurface(ApiSurface.Client).AllowsGuests().RequiresProject();
        foreach (var definition in Definitions)
        {
            Map(rows, definition, "row.", definition.Errors).RequiresScope(definition.Change ? ApiScopes.DatabaseWrite : ApiScopes.DatabaseRead);
        }
    }

    /// <summary>Maps the <c>management</c> twins under <c>/v1/db/{database}/tables/{table}/rows</c> in the module's per database management group.</summary>
    public static void MapManagement(RouteGroupBuilder db)
    {
        var rows = db.MapGroup("/tables/{table}/rows");
        foreach (var definition in Definitions)
        {
            // A console session's change needs Orvano-Csrf (spec 0011). An agent token reaches the twins with the same
            // database scope as the client endpoints (spec 0033), so `orvano db rows` works with one.
            var scope = definition.Change ? ApiScopes.DatabaseWrite : ApiScopes.DatabaseRead;
            var builder = Map(rows, definition, "table_row.", definition.Change ? [.. definition.Errors, AccessErrors.CsrfFailed] : definition.Errors)
                .RequiresRole(definition.Change ? ApiRole.Developer : ApiRole.Viewer)
                .AllowsAgents(scope);

            // Spec 0035: two of the twins are MCP tools.
            if (definition.Name == "list")
            {
                builder.McpTool("query_rows", "Query rows", QueryRowsTool);
            }
            else if (definition.Name == "create_many")
            {
                builder.McpTool("insert_rows", "Insert rows", InsertRowsTool);
            }
        }
    }

    private static RouteHandlerBuilder Map(RouteGroupBuilder group, Definition definition, string prefix, ErrorDefinition[] errors)
    {
        var builder = group.MapMethods(definition.Pattern, [definition.Method], definition.Handler)
            .WithName(prefix + definition.Name)
            .WithSummary(definition.Summary)
            .WithErrors(errors);
        definition.Configure?.Invoke(builder);
        builder.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context).ConfigureAwait(false);
        });
        return builder;
    }

    private static Task<Ok<Page<DbRow>>> ListAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        PageRequest page,
        [Description("Conditions joined by commas, each column.op.value: eq, neq, gt, gte, lt, lte, contains, in.(a,b), is_null.true. Quote a value holding , ( ) or \" in double quotes.")][FromQuery(Name = "filter")] string? filter,
        [Description("Up to 3 columns separated by commas, each with a leading - for descending, such as -created_at,title. Rows tie break on id.")][FromQuery(Name = "sort")] string? sort,
        [Description("The fields to answer, separated by commas: column names, * for every column, and related rows one level deep as column(fields) or key:column(fields).")][FromQuery(Name = "select")] string? select,
        RowRequests requests,
        RowLinks links,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.List, databaseName, table, async call =>
        {
            var failures = new QueryFailures();
            var conditions = filter is null ? [] : RowQuery.CheckFilter(call.Table, RowQuery.ParseFilter(filter), failures);
            var sortKeys = sort is null ? [] : RowQuery.CheckSort(call.Table, RowQuery.ParseSort(sort), failures);
            var selection = select is null ? Selection.All(call.Table) : RowQuery.CheckSelect(call.Context.Schema, call.Table, RowQuery.ParseSelect(select), failures);
            failures.ThrowIfAny();

            var keys = RowEngine.KeysOf(call.Table, sortKeys);
            IReadOnlyList<object?>? after = null;
            if (page.AfterKeys(keys.Count) is { } cursor)
            {
                var values = new object?[keys.Count];
                for (var i = 0; i < keys.Count; i++)
                {
                    if (!RowValues.TryFromCursor(keys[i].Column, cursor[i], out values[i]))
                    {
                        throw PageRequest.InvalidCursor();
                    }
                }

                after = values;
            }

            var (found, rowKeys) = await RowEngine.ListAsync(call.Context, call.Table, conditions, sortKeys, selection, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
            // The extra row only tells whether a next page exists; it is never answered, so it gets no link.
            var rows = await links.DecorateAsync(call.Context, selection, found.Count > page.Limit ? [.. found.Take(page.Limit)] : found, cancellationToken).ConfigureAwait(false);
            rows = found.Count > page.Limit ? [.. rows, found[^1]] : rows;
            var indexed = rows.Select((row, i) => (Row: new DbRow(row), Keys: rowKeys[i])).ToList();
            var built = page.ToPage(indexed, r => r.Keys);
            if (built.NextCursor is { Length: > MaxCursorLength })
            {
                throw RowErrors.Validation([new FieldError("query", "sort", "too_long", "A sort value of the last row is too long to page by. Sort by shorter columns.")]);
            }

            return TypedResults.Ok(new Page<DbRow>([.. built.Data.Select(r => r.Row)], built.NextCursor));
        }, cancellationToken);

    private static Task<Ok<DbRowCount>> CountAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [Description("Conditions joined by commas, each column.op.value: eq, neq, gt, gte, lt, lte, contains, in.(a,b), is_null.true. Quote a value holding , ( ) or \" in double quotes.")][FromQuery(Name = "filter")] string? filter,
        RowRequests requests,
        RowEngine engine,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.Count, databaseName, table, async call =>
        {
            var failures = new QueryFailures();
            var conditions = filter is null ? [] : RowQuery.CheckFilter(call.Table, RowQuery.ParseFilter(filter), failures);
            failures.ThrowIfAny();
            return TypedResults.Ok(new DbRowCount(await RowEngine.CountAsync(call.Context, call.Table, conditions, cancellationToken).ConfigureAwait(false)));
        }, cancellationToken);

    private static Task<Ok<DbRow>> GetAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [FromRoute(Name = "row_id")] string rowId,
        [Description("The fields to answer, separated by commas: column names, * for every column, and related rows one level deep as column(fields) or key:column(fields).")][FromQuery(Name = "select")] string? select,
        RowRequests requests,
        RowLinks links,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.Get, databaseName, table, async call =>
        {
            var selection = RowRequests.SelectionOf(call.Context.Schema, call.Table, select);
            var id = RowRequests.RowIdOf(call.Table, rowId);
            var row = await RowEngine.GetAsync(call.Context, call.Table, id, selection, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new DbRow(await links.DecorateAsync(call.Context, selection, row ?? throw RowErrors.RowNotFound(call.Table.Name), cancellationToken)
                .ConfigureAwait(false)));
        }, cancellationToken);

    private static Task<Created<DbRow>> CreateAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [Description("The fields to answer, separated by commas: column names, * for every column, and related rows one level deep as column(fields) or key:column(fields).")][FromQuery(Name = "select")] string? select,
        RowRequests requests,
        RowEngine engine,
        RowLinks links,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.Create, databaseName, table, async call =>
        {
            var selection = RowRequests.SelectionOf(call.Context.Schema, call.Table, select);
            using var body = RowBody.Parse(BodyOf(call.Http), requests.MaxBodyBytes);
            var input = RowBody.One(call.Table, body.RootElement, create: true, call.Context.Caller.Bypass);
            var (id, answer) = (await engine.CreateAsync(call.Context, call.Table, [input], selection, bulk: false, cancellationToken).ConfigureAwait(false))[0];
            return ApiResults.Created($"{call.Http.Request.Path}/{id:D}", new DbRow(await links.DecorateAsync(call.Context, selection, answer, cancellationToken).ConfigureAwait(false)));
        }, cancellationToken);

    private static Task<Created<DbRowBulkResult>> CreateManyAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [Description("The fields to answer, separated by commas: column names, * for every column, and related rows one level deep as column(fields) or key:column(fields).")][FromQuery(Name = "select")] string? select,
        RowRequests requests,
        RowEngine engine,
        RowLinks links,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.CreateMany, databaseName, table, async call =>
        {
            var selection = RowRequests.SelectionOf(call.Context.Schema, call.Table, select);
            using var body = RowBody.Parse(BodyOf(call.Http), requests.MaxBodyBytes);
            var inputs = RowBody.Many(call.Table, body.RootElement, call.Context.Caller.Bypass);
            var created = await engine.CreateAsync(call.Context, call.Table, inputs, selection, bulk: true, cancellationToken).ConfigureAwait(false);
            var answers = await links.DecorateAsync(call.Context, selection, [.. created.Select(c => c.Answer)], cancellationToken).ConfigureAwait(false);
            return TypedResults.Created((string?)null, new DbRowBulkResult([.. answers.Select(a => new DbRow(a))]));
        }, cancellationToken);

    private static Task<Ok<DbRow>> UpdateAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [FromRoute(Name = "row_id")] string rowId,
        [Description("The fields to answer, separated by commas: column names, * for every column, and related rows one level deep as column(fields) or key:column(fields).")][FromQuery(Name = "select")] string? select,
        RowRequests requests,
        RowEngine engine,
        RowLinks links,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.Update, databaseName, table, async call =>
        {
            var selection = RowRequests.SelectionOf(call.Context.Schema, call.Table, select);
            using var body = RowBody.Parse(BodyOf(call.Http), requests.MaxBodyBytes);
            var input = RowBody.One(call.Table, body.RootElement, create: false, call.Context.Caller.Bypass);
            var id = RowRequests.RowIdOf(call.Table, rowId);
            var row = await engine.UpdateAsync(call.Context, call.Table, id, input, selection, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new DbRow(await links.DecorateAsync(call.Context, selection, row, cancellationToken).ConfigureAwait(false)));
        }, cancellationToken);

    private static Task<NoContent> DeleteAsync(
        [Description(DatabaseNames.PathDescription)][FromRoute(Name = "database")] string databaseName,
        [FromRoute(Name = "table")] string table,
        [FromRoute(Name = "row_id")] string rowId,
        RowRequests requests,
        RowEngine engine,
        CancellationToken cancellationToken) =>
        requests.RunAsync(RowOperation.Delete, databaseName, table, async call =>
        {
            var id = RowRequests.RowIdOf(call.Table, rowId);
            await engine.DeleteAsync(call.Context, call.Table, id, cancellationToken).ConfigureAwait(false);
            return ApiResults.NoContent();
        }, cancellationToken);

    // The body as the JSON middleware buffered it. A body that is not JSON answers 415 like every other endpoint.
    private static ReadOnlyMemory<byte> BodyOf(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            throw new ApiException(PlatformErrors.UnsupportedMediaType, "Send the body as application/json.");
        }

        return context.Features.Get<BufferedBodyFeature>()?.Body ?? ReadOnlyMemory<byte>.Empty;
    }
}
