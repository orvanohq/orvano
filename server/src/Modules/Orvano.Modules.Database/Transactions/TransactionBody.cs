using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Rows;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Transactions;

/// <summary>
/// Walks a server transaction's body into its steps in spec 0038's order of checks (AC-5): unknown keys, then shape
/// (with every created row's ID made and <c>row_ref</c> resolved), then, with the schema, the tables and every step's
/// contents. Each kind answers all of its failures at once (up to 100) and stops at the first kind that fails.
/// </summary>
internal static partial class TransactionBody
{
    public const int MaxSteps = 100;
    public const int MaxRows = 1_000;

    /// <summary>The parse options: a <c>json</c> value may nest <see cref="RowValues.MaxJsonDepth"/> levels inside the body, its steps, a step, its rows and a row.</summary>
    public static readonly JsonDocumentOptions Options = RowBody.WithDepth(RowValues.MaxJsonDepth + 6);

    private static readonly string[] Known = ["op", "table", "ref", "row_id", "row_ref", "data", "rows", "filter", "select"];
    private static readonly string[] CreateKeys = ["op", "table", "data", "ref", "select"];
    private static readonly string[] CreateManyKeys = ["op", "table", "rows", "select"];
    private static readonly string[] UpdateKeys = ["op", "table", "row_id", "row_ref", "data", "filter", "select"];
    private static readonly string[] DeleteKeys = ["op", "table", "row_id", "row_ref", "filter"];

    /// <summary>AC-5 steps 2 and 3: the steps of a parsed body, with their made IDs. No database is touched.</summary>
    public static IReadOnlyList<TransactionStep> Read(JsonElement root)
    {
        CheckUnknown(root);
        var steps = CheckShape(root);
        MakeIds(steps);
        return steps;
    }

    /// <summary>AC-5 step 4, first part: the first step whose table breaks the name rule or is reserved answers <c>404</c>, before any connection is taken.</summary>
    public static void CheckNames(IReadOnlyList<TransactionStep> steps)
    {
        foreach (var step in steps.Where(s => !RowRequests.IsTableName(s.TableName)))
        {
            throw TransactionErrors.TableNotFound(step);
        }
    }

    /// <summary>
    /// AC-5 steps 4 and 5 against the schema: every <c>404</c> table before any <c>403</c> impossible write, then every
    /// step's filter, select and rows, answering unknown columns in filter or select first, then unknown fields in
    /// rows, then every other failure.
    /// </summary>
    public static void Bind(IReadOnlyList<TransactionStep> steps, RowSchema schema, PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(schema);
        foreach (var step in steps)
        {
            var table = schema.Find(step.TableName);
            step.Table = table is null || TableAccess.IsClosed(table.Rules, caller) ? throw TransactionErrors.TableNotFound(step) : table;
        }

        foreach (var step in steps.Where(s => !s.CanEver(caller)))
        {
            var verb = step.Action switch { RowAction.Create => "create", RowAction.Update => "update", _ => "delete" };
            throw TransactionErrors.Name(new ApiException(DatabaseErrors.PermissionDenied, $"The rules of {step.TableName} do not let you {verb} its rows."), step);
        }

        var columns = new List<FieldError>();
        string? columnHint = null;
        var invalid = new List<FieldError>();
        var walk = new WalkFailures();
        var refs = steps.Where(s => s.Ref is not null).ToDictionary(s => s.Ref!, StringComparer.Ordinal);
        foreach (var step in steps)
        {
            var query = new QueryFailures();
            if (step.Filter is not null)
            {
                try
                {
                    step.Guard = RowQuery.CheckFilter(step.Table, RowQuery.ParseFilter(step.Filter), query);
                }
                catch (ApiException exception)
                {
                    invalid.AddRange((exception.Errors ?? []).Select(e => TransactionErrors.Query(e, step)));
                }
            }

            step.Selection = Selection.All(step.Table);
            if (step.Select is not null)
            {
                try
                {
                    step.Selection = RowQuery.CheckSelect(schema, step.Table, RowQuery.ParseSelect(step.Select), query);
                }
                catch (ApiException exception)
                {
                    invalid.AddRange((exception.Errors ?? []).Select(e => TransactionErrors.Query(e, step)));
                }
            }

            columns.AddRange(query.UnknownColumns.Select(e => TransactionErrors.Query(e, step)));
            columnHint ??= query.Hint;
            invalid.AddRange(query.InvalidValues.Select(e => TransactionErrors.Query(e, step)));

            var rows = new RowWalk(step.Table, caller.Bypass, walk, Resolver(step, refs));
            switch (step.Op)
            {
                case DbTransactionOp.Create or DbTransactionOp.Update:
                    var create = step.Op == DbTransactionOp.Create;
                    if (rows.Row(step.Data, $"{step.Path}.data.", $"{step.Path}.data", create) is { } input)
                    {
                        step.Inputs = [input];
                    }

                    break;

                case DbTransactionOp.CreateMany:
                    var inputs = new List<RowInput>();
                    var index = 0;
                    foreach (var row in step.Rows.EnumerateArray())
                    {
                        var path = $"{step.Path}.rows[{index}]";
                        if (rows.Row(row, path + ".", path, create: true) is { } one)
                        {
                            inputs.Add(one);
                        }

                        index++;
                    }

                    step.Inputs = inputs;
                    break;
            }
        }

        if (columns.Count > 0)
        {
            var capped = Cap(columns);
            throw TransactionErrors.Across(DatabaseErrors.ColumnNotFound,
                capped.Count == 1 ? capped[0].Detail : $"{columns.Count} columns are not in their tables.", columnHint, capped, steps);
        }

        if (walk.Unknown.Count > 0)
        {
            var problem = WalkFailures.UnknownProblem(walk.Unknown, walk.Hint);
            throw TransactionErrors.Across(problem.Definition, problem.Detail, problem.Hint, walk.Unknown, steps);
        }

        var failures = Cap([.. invalid, .. walk.Errors]);
        if (failures.Count > 0)
        {
            throw TransactionErrors.Across(PlatformErrors.ValidationFailed,
                failures.Count == 1 ? "1 field failed validation." : $"{failures.Count} fields failed validation.", null, failures, steps);
        }
    }

    // A relation column's {"$ref": "name"} (spec 0038, AC-6): exactly that object, naming an earlier create step whose
    // table is the column's target.
    private static RefResolver Resolver(TransactionStep step, Dictionary<string, TransactionStep> refs) =>
        (RowColumn column, JsonElement marker, out Guid id, out string detail) =>
        {
            id = Guid.Empty;
            var properties = marker.EnumerateObject().ToList();
            if (properties is not [{ Name: "$ref", Value.ValueKind: JsonValueKind.String } only])
            {
                detail = "A ref is an object holding only $ref and the ref of an earlier create step.";
                return false;
            }

            var name = only.Value.GetString()!;
            if (!refs.TryGetValue(name, out var target) || target.Index >= step.Index)
            {
                detail = $"No earlier create step has the ref '{Shorten(name)}'.";
                return false;
            }

            if (target.TableName != column.Model.References)
            {
                detail = $"The ref '{name}' is a row of {target.TableName}, but {column.Name} points at {column.Model.References}.";
                return false;
            }

            id = target.MadeIds[0];
            detail = "";
            return true;
        };

    // Unknown keys anywhere (AC-5 step 2): the body takes only steps; a step takes only its op's keys, and a known key
    // its op does not take is unknown too.
    private static void CheckUnknown(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var unknown = new List<FieldError>();
        string? hint = null;
        foreach (var property in root.EnumerateObject().Where(p => p.Name != "steps"))
        {
            Add(unknown, new FieldError("body", Shorten(property.Name), "unknown_field", "This field is not known."));
            hint ??= "A transaction body holds only steps.";
        }

        if (root.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind == JsonValueKind.Object)
                {
                    var op = step.TryGetProperty("op", out var opValue) && opValue.ValueKind == JsonValueKind.String ? TransactionStep.OpOf(opValue.GetString()) : null;
                    var takes = op is { } known ? KeysOf(known) : Known;
                    foreach (var property in step.EnumerateObject().Where(p => !takes.Contains(p.Name, StringComparer.Ordinal)
                        && !(p.Value.ValueKind == JsonValueKind.Null && Known.Contains(p.Name, StringComparer.Ordinal))))
                    {
                        var isKnown = Known.Contains(property.Name, StringComparer.Ordinal);
                        Add(unknown, new FieldError("body", $"steps[{index}].{Shorten(property.Name)}", "unknown_field",
                            isKnown ? $"A {TransactionStep.OpName(op!.Value)} step does not take {property.Name}." : "This field is not known."));
                        hint ??= op is { } named ? $"A {TransactionStep.OpName(named)} step takes {string.Join(", ", KeysOf(named))}." : null;
                    }
                }

                index++;
            }
        }

        if (unknown.Count > 0)
        {
            throw WalkFailures.UnknownProblem(unknown, hint);
        }
    }

    // An optional field sent as null counts as left out (the contract's optional fields are nullable, spec 0038).
    private static bool Present(JsonElement element, string key, out JsonElement value) =>
        element.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;

    private static string[] KeysOf(DbTransactionOp op) => op switch
    {
        DbTransactionOp.Create => CreateKeys,
        DbTransactionOp.CreateMany => CreateManyKeys,
        DbTransactionOp.Update => UpdateKeys,
        _ => DeleteKeys,
    };

    // The shape (AC-5 step 3): every failure of every step, then the 1,000 rows in all.
    private static List<TransactionStep> CheckShape(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw RowErrors.Validation([new FieldError("body", "body", "invalid_type", "The body is an object: { \"steps\": [ ... ] }.")]);
        }

        if (!root.TryGetProperty("steps", out var list))
        {
            throw RowErrors.Validation([new FieldError("body", "steps", "required", "This field is required.")]);
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            throw RowErrors.Validation([new FieldError("body", "steps", "invalid_type", "steps is an array of step objects.")]);
        }

        var count = list.GetArrayLength();
        if (count is 0 or > MaxSteps)
        {
            throw RowErrors.Validation([new FieldError("body", "steps", count == 0 ? "too_short" : "too_long", $"steps holds 1 to {MaxSteps} steps.")]);
        }

        var errors = new List<FieldError>();
        var steps = new List<TransactionStep>(count);
        var refs = new Dictionary<string, (int Index, string Table)>(StringComparer.Ordinal);
        var rows = 0;
        var index = 0;
        foreach (var element in list.EnumerateArray())
        {
            var before = errors.Count;
            var step = ShapeOf(element, index, errors, refs);
            if (step is not null)
            {
                rows += step.RowCount;
                if (errors.Count == before)
                {
                    steps.Add(step);
                }
            }

            index++;
        }

        if (rows > MaxRows)
        {
            Add(errors, new FieldError("body", "steps", "too_long", $"A transaction touches at most {MaxRows} rows in all; a create_many step counts its rows."));
        }

        if (errors.Count > 0)
        {
            throw RowErrors.Validation(errors);
        }

        return steps;
    }

    private static TransactionStep? ShapeOf(JsonElement element, int index, List<FieldError> errors, Dictionary<string, (int Index, string Table)> refs)
    {
        var path = $"steps[{index}]";
        if (element.ValueKind != JsonValueKind.Object)
        {
            Add(errors, new FieldError("body", path, "invalid_type", "A step is an object with op and table."));
            return null;
        }

        DbTransactionOp? op = null;
        if (!element.TryGetProperty("op", out var opValue))
        {
            Add(errors, new FieldError("body", path + ".op", "required", "This field is required."));
        }
        else if (opValue.ValueKind != JsonValueKind.String || TransactionStep.OpOf(opValue.GetString()) is not { } parsed)
        {
            Add(errors, new FieldError("body", path + ".op", "invalid_value", "op is one of create, create_many, update or delete."));
        }
        else
        {
            op = parsed;
        }

        string? table = null;
        if (!element.TryGetProperty("table", out var tableValue))
        {
            Add(errors, new FieldError("body", path + ".table", "required", "This field is required."));
        }
        else if (tableValue.ValueKind != JsonValueKind.String)
        {
            Add(errors, new FieldError("body", path + ".table", "invalid_type", "table is a string."));
        }
        else
        {
            table = tableValue.GetString()!;
        }

        var filter = Text(element, "filter", path, errors);
        var select = Text(element, "select", path, errors);
        if (op is not { } kind || table is null)
        {
            return null;
        }

        JsonElement data = default;
        JsonElement rows = default;
        string? name = null;
        Guid? rowId = null;
        int? rowRef = null;
        switch (kind)
        {
            case DbTransactionOp.Create:
                data = DataOf(element, path, errors, update: false);
                name = RefOf(element, index, table, errors, refs);
                break;

            case DbTransactionOp.CreateMany:
                if (!Present(element, "rows", out rows))
                {
                    Add(errors, new FieldError("body", path + ".rows", "required", "This field is required."));
                    return null;
                }

                if (rows.ValueKind != JsonValueKind.Array)
                {
                    Add(errors, new FieldError("body", path + ".rows", "invalid_type", "rows is an array of row objects."));
                    return null;
                }

                var length = rows.GetArrayLength();
                if (length is 0 or > MaxRows)
                {
                    Add(errors, new FieldError("body", path + ".rows", length == 0 ? "too_short" : "too_long", $"rows holds 1 to {MaxRows} rows."));
                    return null;
                }

                break;

            case DbTransactionOp.Update:
                (rowId, rowRef) = RowOf(element, path, table, errors, refs);
                data = DataOf(element, path, errors, update: true);
                break;

            default:
                (rowId, rowRef) = RowOf(element, path, table, errors, refs);
                break;
        }

        return new TransactionStep
        {
            Index = index,
            Op = kind,
            TableName = table,
            Ref = name,
            RowId = rowId,
            RowRefStep = rowRef,
            Data = data,
            Rows = rows,
            Filter = filter,
            Select = select,
        };
    }

    private static JsonElement DataOf(JsonElement element, string path, List<FieldError> errors, bool update)
    {
        if (!Present(element, "data", out var data))
        {
            Add(errors, new FieldError("body", path + ".data", "required", "This field is required."));
            return default;
        }

        if (data.ValueKind != JsonValueKind.Object)
        {
            Add(errors, new FieldError("body", path + ".data", "invalid_type", "data is an object of column names and values."));
            return default;
        }

        if (update && !data.EnumerateObject().Any())
        {
            Add(errors, new FieldError("body", path + ".data", "required", "Send at least one column to change."));
        }

        return data;
    }

    private static string? RefOf(JsonElement element, int index, string table, List<FieldError> errors, Dictionary<string, (int Index, string Table)> refs)
    {
        var path = $"steps[{index}]";
        if (!Present(element, "ref", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String || !RefName().IsMatch(value.GetString()!))
        {
            Add(errors, new FieldError("body", path + ".ref", "invalid_value", "ref is 1 to 63 lowercase letters, digits and underscores, starting with a letter."));
            return null;
        }

        var name = value.GetString()!;
        if (!refs.TryAdd(name, (index, table)))
        {
            Add(errors, new FieldError("body", path + ".ref", "invalid_value", $"An earlier step already has the ref '{name}'."));
            return null;
        }

        return name;
    }

    private static (Guid? RowId, int? RowRef) RowOf(JsonElement element, string path, string table, List<FieldError> errors, Dictionary<string, (int Index, string Table)> refs)
    {
        var hasId = Present(element, "row_id", out var id);
        var hasRef = Present(element, "row_ref", out var named);
        if (hasId && hasRef)
        {
            Add(errors, new FieldError("body", path + ".row_ref", "invalid_value", "Send row_id or row_ref, not both."));
            return (null, null);
        }

        if (!hasId && !hasRef)
        {
            Add(errors, new FieldError("body", path + ".row_id", "required", "Send row_id or row_ref."));
            return (null, null);
        }

        if (hasId)
        {
            if (id.ValueKind == JsonValueKind.String && Guid.TryParseExact(id.GetString(), "D", out var rowId))
            {
                return (rowId, null);
            }

            Add(errors, new FieldError("body", path + ".row_id", "invalid_value", "row_id is a row's UUID."));
            return (null, null);
        }

        if (named.ValueKind == JsonValueKind.String && refs.TryGetValue(named.GetString()!, out var target) && target.Table == table)
        {
            return (null, target.Index);
        }

        Add(errors, new FieldError("body", path + ".row_ref", "invalid_value",
            named.ValueKind == JsonValueKind.String && refs.ContainsKey(named.GetString()!)
                ? "row_ref names a create step on another table."
                : "row_ref names the ref of an earlier create step on the same table."));
        return (null, null);
    }

    private static string? Text(JsonElement element, string key, string path, List<FieldError> errors)
    {
        if (!Present(element, key, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length == 0)
        {
            Add(errors, new FieldError("body", $"{path}.{key}", value.ValueKind == JsonValueKind.String ? "invalid_value" : "invalid_type", $"{key} is a non empty string."));
            return null;
        }

        return value.GetString();
    }

    // Every created row's ID, made now and sorted across the transaction as Postgres orders UUIDs (their text), so IDs
    // ascend in step and input order like a bulk insert's (AC-6); row_ref then resolves to its step's ID.
    private static void MakeIds(List<TransactionStep> steps)
    {
        var creating = steps.Where(s => s.Action == RowAction.Create).ToList();
        var ids = new Queue<Guid>(Enumerable.Range(0, creating.Sum(s => s.RowCount)).Select(_ => Guid.CreateVersion7()).OrderBy(g => g.ToString("D"), StringComparer.Ordinal));
        foreach (var step in creating)
        {
            step.MadeIds = [.. Enumerable.Range(0, step.RowCount).Select(_ => ids.Dequeue())];
        }

        foreach (var step in steps.Where(s => s.RowRefStep is not null))
        {
            step.RowId = steps.First(s => s.Index == step.RowRefStep).MadeIds[0];
        }
    }

    private static List<FieldError> Cap(List<FieldError> errors) => errors.Count <= RowBody.MaxErrors ? errors : errors[..RowBody.MaxErrors];

    private static void Add(List<FieldError> errors, FieldError error)
    {
        if (errors.Count < RowBody.MaxErrors)
        {
            errors.Add(error);
        }
    }

    private static string Shorten(string text) => text.Length <= 63 ? text : text[..63];

    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RefName();
}
