using System.CommandLine;
using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db rows list|get|count|insert|update|delete &lt;table&gt;</c> (spec 0032, AC-23): the rows of a table
/// through the management twins under <c>/v1/db/{database}/tables/{table}/rows</c> (<c>--database</c>, default <c>default</c>, spec 0094), as the signed in member (rules do not apply;
/// viewers read, developers change).
/// </summary>
internal static class RowsCommand
{
    private const int MaxBulkRows = 1_000;

    private static readonly Argument<string> Table = new("table") { Description = "The table, such as posts." };
    private static readonly Argument<string> RowId = new("row_id") { Description = "The row's ID, a UUID." };
    private static readonly Option<string?> Filter = new("--filter") { Description = "Conditions joined by commas, each column.op.value, such as published.eq.true,title.contains.hello." };
    private static readonly Option<string?> Sort = new("--sort") { Description = "Up to 3 columns separated by commas, - for descending, such as -created_at,title." };
    private static readonly Option<string?> Select = new("--select") { Description = "The fields to answer, such as id,title,author_id(name)." };
    private static readonly Option<int?> Limit = new("--limit") { Description = "Rows per page, 1 to 200 (default 50)." };
    private static readonly Option<string?> Cursor = new("--cursor") { Description = "The next_cursor of the previous page." };
    private static readonly Option<bool> All = new("--all") { Description = "Follow next_cursor and print every matching row." };
    private static readonly Option<string?> Data = new("--data") { Description = "The row as JSON: an object, or (insert only) an array of 1 to 1,000 objects." };
    private static readonly Option<string?> FileOption = new("--file") { Description = "Read the JSON from a file, or from stdin with -." };

    public static Command Create(CliHost host)
    {
        var list = new Command("list", "List rows of a table, filtered, sorted and shaped.") { Table, Filter, Sort, Select, Limit, Cursor, All, DbCommands.Database };
        list.SetAction(Cli.Action(host, ListAsync));
        var get = new Command("get", "Show one row.") { Table, RowId, Select, DbCommands.Database };
        get.SetAction(Cli.Action(host, GetAsync));
        var count = new Command("count", "Count the rows of a table matching a filter.") { Table, Filter, DbCommands.Database };
        count.SetAction(Cli.Action(host, CountAsync));
        var insert = new Command("insert", "Create one row from an object, or 1 to 1,000 rows at once from an array.") { Table, Data, FileOption, Select, DbCommands.Database };
        insert.SetAction(Cli.Action(host, InsertAsync));
        var update = new Command("update", "Change the columns given in an object; the rest keep their values.") { Table, RowId, Data, FileOption, Select, DbCommands.Database };
        update.SetAction(Cli.Action(host, UpdateAsync));
        var delete = new Command("delete", "Delete one row.") { Table, RowId, DbCommands.Database };
        delete.SetAction(Cli.Action(host, DeleteAsync));
        return new Command("rows", "Read and change the rows of a table, as a project member (rules do not apply).") { list, get, count, insert, update, delete };
    }

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var table = parse.GetValue(Table)!;
        var all = parse.GetValue(All);
        if (all && parse.GetValue(Cursor) is not null)
        {
            throw CliErrors.Usage("--all starts from the first page, so it takes no --cursor.");
        }

        if (parse.GetValue(Limit) is { } limit && limit is < 1 or > 200)
        {
            throw CliErrors.Usage("--limit is 1 to 200.");
        }

        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        var rows = new List<JsonElement>();
        string? next = parse.GetValue(Cursor);
        await DbCommands.InProjectAsync(project, async () =>
        {
            do
            {
                var page = await api.GetAsync(RowsPath(parse, table, "", Query(("filter", parse.GetValue(Filter)), ("sort", parse.GetValue(Sort)), ("select", parse.GetValue(Select)),
                    ("limit", parse.GetValue(Limit)?.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("cursor", next))),
                    CliJsonContext.Default.RowPage, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
                rows.AddRange(page.Data);
                next = page.NextCursor;
            }
            while (all && next is not null);
        }).ConfigureAwait(false);

        var result = new RowsResult(context.DryRun ? true : null, rows, next);
        context.Output.Result(result, CliJsonContext.Default.RowsResult, text =>
        {
            foreach (var row in rows)
            {
                text.WriteLine(row.GetRawText());
            }

            text.WriteLine(rows.Count == 1 ? "1 row." : $"{rows.Count} rows.");
            if (next is not null)
            {
                text.WriteLine($"More rows follow. Run again with --cursor {next}, or use --all.");
            }
        });
    }

    private static async Task GetAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        JsonElement row = default;
        await DbCommands.InProjectAsync(project, async () => row = await api.GetAsync(
            RowsPath(parse, parse.GetValue(Table)!, "/" + Uri.EscapeDataString(parse.GetValue(RowId)!), Query(("select", parse.GetValue(Select)))),
            CliJsonContext.Default.JsonElement, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false)).ConfigureAwait(false);
        PrintRow(context, row, null);
    }

    private static async Task CountAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        long count = 0;
        await DbCommands.InProjectAsync(project, async () => count = (await api.GetAsync(RowsPath(parse, parse.GetValue(Table)!, "/count", Query(("filter", parse.GetValue(Filter)))),
            CliJsonContext.Default.RowCount, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false)).Count).ConfigureAwait(false);
        context.Output.Result(new RowCountResult(count), CliJsonContext.Default.RowCountResult, text => text.WriteLine(count == 1 ? "1 row." : $"{count} rows."));
    }

    private static async Task InsertAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var table = parse.GetValue(Table)!;
        var body = ReadBody(context, parse);
        if (body.ValueKind == JsonValueKind.Array && body.GetArrayLength() is < 1 or > MaxBulkRows)
        {
            throw CliErrors.Usage($"An array holds 1 to {MaxBulkRows} rows.", "Split a bigger load into several inserts.");
        }

        if (body.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            throw CliErrors.Usage("insert takes a JSON object (one row) or an array of objects (many rows).");
        }

        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        var options = new CallOptions { Project = project.Id, DryRun = context.DryRun };
        var select = Query(("select", parse.GetValue(Select)));
        await DbCommands.InProjectAsync(project, async () =>
        {
            if (body.ValueKind == JsonValueKind.Object)
            {
                var row = await SendAsync(api, HttpMethod.Post, RowsPath(parse, table, "", select), body, CliJsonContext.Default.JsonElement, options, cancellationToken).ConfigureAwait(false);
                PrintRow(context, row, "Created");
                return;
            }

            var answer = await SendAsync(api, HttpMethod.Post, RowsPath(parse, table, "/bulk", select), new RowBulkRequest(body), CliJsonContext.Default.RowBulkRequest, options, cancellationToken).ConfigureAwait(false);
            var rows = answer is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("data", out var data) ? [.. data.EnumerateArray()] : new List<JsonElement>();
            context.Output.Result(new RowsResult(context.DryRun ? true : null, rows, null), CliJsonContext.Default.RowsResult, text =>
            {
                foreach (var row in rows)
                {
                    text.WriteLine(row.GetRawText());
                }

                text.WriteLine(context.DryRun ? $"Dry run: would create {rows.Count} rows. Nothing changed." : $"Created {rows.Count} rows.");
            });
        }).ConfigureAwait(false);
    }

    private static async Task UpdateAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var body = ReadBody(context, parse);
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw CliErrors.Usage("update takes a JSON object of the columns to change.");
        }

        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        var options = new CallOptions { Project = project.Id, DryRun = context.DryRun };
        await DbCommands.InProjectAsync(project, async () =>
        {
            var path = RowsPath(parse, parse.GetValue(Table)!, "/" + Uri.EscapeDataString(parse.GetValue(RowId)!), Query(("select", parse.GetValue(Select))));
            PrintRow(context, await SendAsync(api, HttpMethod.Patch, path, body, CliJsonContext.Default.JsonElement, options, cancellationToken).ConfigureAwait(false), "Updated");
        }).ConfigureAwait(false);
    }

    private static async Task DeleteAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var table = parse.GetValue(Table)!;
        var rowId = parse.GetValue(RowId)!;
        var (api, project) = await ConnectAsync(context, cancellationToken).ConfigureAwait(false);
        using var _ = api;
        var options = new CallOptions { Project = project.Id, DryRun = context.DryRun };
        await DbCommands.InProjectAsync(project, async () =>
        {
            if (context.DryRun)
            {
                await api.CallAsync<object, DryRunEnvelope>(HttpMethod.Delete, RowsPath(parse, table, "/" + Uri.EscapeDataString(rowId), ""), null, null, CliJsonContext.Default.DryRunEnvelope,
                    options, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await api.DeleteAsync(RowsPath(parse, table, "/" + Uri.EscapeDataString(rowId), ""), options, cancellationToken).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        context.Output.Result(new RowResult(context.DryRun ? true : null, null), CliJsonContext.Default.RowResult, text => text.WriteLine(context.DryRun
            ? $"Dry run: would delete the row {rowId} of {table}. Nothing changed."
            : $"Deleted the row {rowId} of {table}."));
    }

    // A change answers the row; a dry run answers the envelope, whose result is the row it would send.
    private static async Task<JsonElement?> SendAsync<TRequest>(ApiClient api, HttpMethod method, string path, TRequest body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> request,
        CallOptions options, CancellationToken cancellationToken)
    {
        if (options.DryRun)
        {
            return (await api.CallAsync(method, path, body, request, CliJsonContext.Default.DryRunEnvelope, options, cancellationToken).ConfigureAwait(false)).Result;
        }

        return await api.CallAsync(method, path, body, request, CliJsonContext.Default.JsonElement, options, cancellationToken).ConfigureAwait(false);
    }

    private static void PrintRow(CliContext context, JsonElement? row, string? verb) =>
        context.Output.Result(new RowResult(context.DryRun && verb is not null ? true : null, row), CliJsonContext.Default.RowResult, text =>
        {
            if (row is { } value)
            {
                text.WriteLine(value.GetRawText());
            }

            if (verb is not null)
            {
                text.WriteLine(context.DryRun ? $"Dry run: {verb.ToLowerInvariant()} nothing. The row above is what the server would answer." : $"{verb} the row.");
            }
        });

    private static JsonElement ReadBody(CliContext context, ParseResult parse)
    {
        var data = parse.GetValue(Data);
        var file = parse.GetValue(FileOption);
        if ((data is null) == (file is null))
        {
            throw CliErrors.Usage("Give the row with exactly one of --data <json> or --file <path|->.");
        }

        string text;
        if (data is not null)
        {
            text = data;
        }
        else if (file == "-")
        {
            text = context.Host.In.ReadToEnd();
        }
        else
        {
            var path = System.IO.Path.Combine(context.Host.WorkingDirectory, file!);
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw CliErrors.Usage($"Could not read {path}: {e.Message}");
            }
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw CliErrors.Usage($"The row is not valid JSON: {e.Message}");
        }
    }

    private static async Task<(ApiClient Api, ProjectRef Project)> ConnectAsync(CliContext context, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        var api = context.Api(instance, credential);
        try
        {
            return (api, await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false));
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    private static string RowsPath(ParseResult parse, string table, string rest, string query) =>
        $"{DbCommands.Base(DbCommands.DatabaseOf(parse))}/tables/{Uri.EscapeDataString(table)}/rows{rest}{query}";

    private static string Query(params (string Name, string? Value)[] values)
    {
        var parts = values.Where(v => v.Value is not null).Select(v => $"{v.Name}={Uri.EscapeDataString(v.Value!)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }
}
