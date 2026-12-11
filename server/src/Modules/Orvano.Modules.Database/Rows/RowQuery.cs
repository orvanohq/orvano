using System.Text;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Changes;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Rows;

internal enum FilterOp
{
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    In,
    Contains,
    IsNull,
}

/// <summary>One parsed condition, before it is checked against a table.</summary>
internal sealed record FilterSyntax(int Index, string Column, FilterOp Op, IReadOnlyList<string> Values);

/// <summary>One parsed sort key.</summary>
internal sealed record SortSyntax(int Index, string Column, bool Descending);

/// <summary>One parsed <c>select</c> item: <c>*</c>, a column, or an expansion with its fields.</summary>
internal sealed record SelectSyntax(string? Column, bool Star, string? Key, IReadOnlyList<string>? Fields);

/// <summary>A condition checked against a table: the column and the parsed value (or list, or the null test).</summary>
internal sealed record Condition(RowColumn Column, FilterOp Op, object? Value, IReadOnlyList<object>? List, bool IsNull);

/// <summary>A sort key checked against a table.</summary>
internal sealed record SortKey(RowColumn Column, bool Descending);

/// <summary>An answered field: its key in the answer and its column.</summary>
internal sealed record SelectedField(string Key, RowColumn Column);

/// <summary>A relation expanded one level deep under <see cref="Key"/>.</summary>
internal sealed record Expansion(string Key, RowColumn Column, RowTable Target, IReadOnlyList<RowColumn> Fields);

/// <summary>What a request answers: fields in order, then expansions in request order.</summary>
internal sealed record Selection(IReadOnlyList<SelectedField> Fields, IReadOnlyList<Expansion> Expansions)
{
    public static Selection All(RowTable table) => new([.. table.Columns.Select(c => new SelectedField(c.Name, c))], []);
}

/// <summary>
/// The Rows API's query language (spec 0032, "Query grammar"): hand written parsers for <c>filter</c>, <c>sort</c> and
/// <c>select</c> that report the first syntax error with its position, then checks against a table that report every
/// failure. No regular expression runs over a whole string, and nothing here reaches SQL as text.
/// </summary>
internal static class RowQuery
{
    public const int MaxFilterLength = 4_096;
    public const int MaxConditions = 20;
    public const int MaxInValues = 100;
    public const int MaxSortKeys = 3;
    public const int MaxSelectLength = 2_048;
    public const int MaxExpansions = 10;

    // ---- filter

    public static IReadOnlyList<FilterSyntax> ParseFilter(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxFilterLength)
        {
            throw Invalid("filter", "too_long", $"filter is at most {MaxFilterLength} characters.");
        }

        var conditions = new List<FilterSyntax>();
        var at = 0;
        while (true)
        {
            var column = ReadName(text, ref at, "filter", "a column name");
            Expect(text, ref at, '.', "filter", "a . after the column name");
            var opStart = at;
            while (at < text.Length && text[at] != '.')
            {
                at++;
            }

            var opText = text[opStart..at];
            FilterOp op = opText switch
            {
                "eq" => FilterOp.Eq,
                "neq" => FilterOp.Neq,
                "gt" => FilterOp.Gt,
                "gte" => FilterOp.Gte,
                "lt" => FilterOp.Lt,
                "lte" => FilterOp.Lte,
                "in" => FilterOp.In,
                "contains" => FilterOp.Contains,
                "is_null" => FilterOp.IsNull,
                _ => throw Syntax("filter", opStart, $"'{Shorten(opText)}' is not an operator. Use eq, neq, gt, gte, lt, lte, in, contains or is_null."),
            };
            Expect(text, ref at, '.', "filter", "a . after the operator");

            var values = new List<string>();
            if (op == FilterOp.In)
            {
                Expect(text, ref at, '(', "filter", "a ( to open the in list");
                while (true)
                {
                    values.Add(ReadScalar(text, ref at));
                    if (at < text.Length && text[at] == ',')
                    {
                        at++;
                        continue;
                    }

                    Expect(text, ref at, ')', "filter", "a , or a ) to close the in list");
                    break;
                }

                if (values.Count > MaxInValues)
                {
                    throw Invalid($"filter[{conditions.Count}]", "too_long", $"An in list holds 1 to {MaxInValues} values.");
                }
            }
            else
            {
                values.Add(ReadScalar(text, ref at));
            }

            conditions.Add(new FilterSyntax(conditions.Count, column, op, values));
            if (conditions.Count > MaxConditions)
            {
                throw Invalid("filter", "too_long", $"filter holds at most {MaxConditions} conditions.");
            }

            if (at == text.Length)
            {
                return conditions;
            }

            Expect(text, ref at, ',', "filter", "a , before the next condition");
        }
    }

    public static IReadOnlyList<Condition> CheckFilter(RowTable table, IReadOnlyList<FilterSyntax> syntax, QueryFailures failures)
    {
        ArgumentNullException.ThrowIfNull(table);
        var checkedConditions = new List<Condition>();
        foreach (var condition in syntax)
        {
            var field = $"filter[{condition.Index}]";
            if (table.Find(condition.Column) is not { } column)
            {
                failures.Unknown(field, table, condition.Column);
                continue;
            }

            if (!Fits(column, condition.Op))
            {
                failures.Invalid(field, "invalid_value", $"{OpName(condition.Op)} does not apply to the {KindName(column)} column {column.Name}.");
                continue;
            }

            switch (condition.Op)
            {
                case FilterOp.IsNull:
                    if (condition.Values[0] is not ("true" or "false"))
                    {
                        failures.Invalid(field, "invalid_value", "is_null takes true or false.");
                        continue;
                    }

                    checkedConditions.Add(new Condition(column, condition.Op, null, null, condition.Values[0] == "true"));
                    break;

                case FilterOp.In:
                    var list = new List<object>();
                    foreach (var value in condition.Values)
                    {
                        if (!RowValues.TryFromText(column, value, out var parsed, out var detail))
                        {
                            failures.Invalid(field, "invalid_value", detail);
                            list = null;
                            break;
                        }

                        list.Add(parsed!);
                    }

                    if (list is not null)
                    {
                        checkedConditions.Add(new Condition(column, condition.Op, null, list, false));
                    }

                    break;

                default:
                    if (!RowValues.TryFromText(column, condition.Values[0], out var one, out var why))
                    {
                        failures.Invalid(field, "invalid_value", why);
                        continue;
                    }

                    checkedConditions.Add(new Condition(column, condition.Op, one, null, false));
                    break;
            }
        }

        return checkedConditions;
    }

    // ---- sort

    public static IReadOnlyList<SortSyntax> ParseSort(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var keys = new List<SortSyntax>();
        var at = 0;
        while (true)
        {
            var descending = at < text.Length && text[at] == '-';
            if (descending)
            {
                at++;
            }

            keys.Add(new SortSyntax(keys.Count, ReadName(text, ref at, "sort", "a column name"), descending));
            if (keys.Count > MaxSortKeys)
            {
                throw Invalid($"sort[{MaxSortKeys}]", "too_long", $"sort takes at most {MaxSortKeys} columns.");
            }

            if (at == text.Length)
            {
                return keys;
            }

            Expect(text, ref at, ',', "sort", "a , before the next column");
        }
    }

    public static IReadOnlyList<SortKey> CheckSort(RowTable table, IReadOnlyList<SortSyntax> syntax, QueryFailures failures)
    {
        ArgumentNullException.ThrowIfNull(table);
        var keys = new List<SortKey>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in syntax)
        {
            var field = $"sort[{key.Index}]";
            if (!seen.Add(key.Column))
            {
                failures.Invalid(field, "invalid_value", $"{key.Column} is already a sort key.");
                continue;
            }

            if (table.Find(key.Column) is not { } column)
            {
                failures.Unknown(field, table, key.Column);
                continue;
            }

            if (column.Kind == ValueKind.Json)
            {
                failures.Invalid(field, "invalid_value", $"The json column {column.Name} cannot be sorted.");
                continue;
            }

            keys.Add(new SortKey(column, key.Descending));
        }

        return keys;
    }

    // ---- select

    public static IReadOnlyList<SelectSyntax> ParseSelect(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxSelectLength)
        {
            throw Invalid("select", "too_long", $"select is at most {MaxSelectLength} characters.");
        }

        var items = new List<SelectSyntax>();
        var at = 0;
        while (true)
        {
            if (at < text.Length && text[at] == '*')
            {
                at++;
                items.Add(new SelectSyntax(null, true, null, null));
            }
            else
            {
                var first = ReadName(text, ref at, "select", "a column name or *");
                string? key = null;
                var column = first;
                if (at < text.Length && text[at] == ':')
                {
                    at++;
                    key = first;
                    column = ReadName(text, ref at, "select", "the relation column after the key");
                    if (at >= text.Length || text[at] != '(')
                    {
                        throw Syntax("select", at, "A key: names an expansion, so the column needs a ( list of fields ).");
                    }
                }

                if (at < text.Length && text[at] == '(')
                {
                    at++;
                    var fields = new List<string>();
                    while (true)
                    {
                        if (at < text.Length && text[at] == '*')
                        {
                            at++;
                            fields.Add("*");
                        }
                        else
                        {
                            fields.Add(ReadName(text, ref at, "select", "a field name or *"));
                        }

                        if (at < text.Length && text[at] == '(')
                        {
                            throw Syntax("select", at, "An expansion goes one level deep; it cannot expand again.");
                        }

                        if (at < text.Length && text[at] == ',')
                        {
                            at++;
                            continue;
                        }

                        Expect(text, ref at, ')', "select", "a , or a ) to close the field list");
                        break;
                    }

                    items.Add(new SelectSyntax(column, false, key, fields));
                }
                else
                {
                    items.Add(new SelectSyntax(column, false, null, null));
                }
            }

            if (at == text.Length)
            {
                return items;
            }

            Expect(text, ref at, ',', "select", "a , before the next item");
        }
    }

    public static Selection CheckSelect(RowSchema schema, RowTable table, IReadOnlyList<SelectSyntax> syntax, QueryFailures failures)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        var fields = new List<SelectedField>();
        var expansions = new List<Expansion>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var expansionCount = 0;

        foreach (var item in syntax)
        {
            if (item.Star)
            {
                foreach (var column in table.Columns.Where(c => keys.Add(c.Name)))
                {
                    fields.Add(new SelectedField(column.Name, column));
                }

                continue;
            }

            if (table.Find(item.Column!) is not { } found)
            {
                failures.Unknown("select", table, item.Column!);
                continue;
            }

            if (item.Fields is null)
            {
                if (keys.Add(found.Name))
                {
                    fields.Add(new SelectedField(found.Name, found));
                }
                else if (!syntax.Any(s => s.Star))
                {
                    failures.Invalid("select", "invalid_value", $"{found.Name} is selected twice.");
                }

                continue;
            }

            expansionCount++;
            if (!found.IsRelation || schema.Find(found.Model.References!) is not { } target)
            {
                failures.Invalid("select", "invalid_value", $"{found.Name} is not a relation column, so it cannot be expanded.");
                continue;
            }

            var key = item.Key;
            if (key is null)
            {
                if (!found.Name.EndsWith("_id", StringComparison.Ordinal) || found.Name.Length <= 3)
                {
                    failures.Invalid("select", "invalid_value", $"{found.Name} does not end in _id, so its expansion needs a key: <key>:{found.Name}(…).");
                    continue;
                }

                key = found.Name[..^3];
            }

            var targetFields = new List<RowColumn>();
            var fieldNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in item.Fields)
            {
                if (name == "*")
                {
                    targetFields.AddRange(target.Columns.Where(c => fieldNames.Add(c.Name)));
                }
                else if (target.Find(name) is not { } field)
                {
                    failures.Unknown("select", target, name);
                }
                else if (fieldNames.Add(name))
                {
                    targetFields.Add(field);
                }
                else if (!item.Fields.Contains("*"))
                {
                    failures.Invalid("select", "invalid_value", $"{name} is selected twice in the expansion {key}.");
                }
            }

            expansions.Add(new Expansion(key, found, target, targetFields));
        }

        foreach (var expansion in expansions)
        {
            if (!keys.Add(expansion.Key))
            {
                failures.Invalid("select", "invalid_value", $"The expansion key {expansion.Key} repeats another answered field.");
            }
        }

        if (expansionCount > MaxExpansions)
        {
            failures.Invalid("select", "too_long", $"select holds at most {MaxExpansions} expansions.");
        }

        return new Selection(fields, expansions);
    }

    // ---- shared

    public static bool Fits(RowColumn column, FilterOp op) => op switch
    {
        FilterOp.IsNull => true,
        FilterOp.Eq or FilterOp.Neq or FilterOp.In => column.Kind != ValueKind.Json,
        FilterOp.Gt or FilterOp.Gte or FilterOp.Lt or FilterOp.Lte => column.Kind is not (ValueKind.Boolean or ValueKind.Json or ValueKind.Owner or ValueKind.File),
        FilterOp.Contains => column.Kind == ValueKind.Text,
        _ => false,
    };

    public static string OpName(FilterOp op) => op switch
    {
        FilterOp.Eq => "eq",
        FilterOp.Neq => "neq",
        FilterOp.Gt => "gt",
        FilterOp.Gte => "gte",
        FilterOp.Lt => "lt",
        FilterOp.Lte => "lte",
        FilterOp.In => "in",
        FilterOp.Contains => "contains",
        _ => "is_null",
    };

    private static string KindName(RowColumn column) => column.IsOwner ? "owner_id" : column.Kind switch
    {
        ValueKind.Uuid => column.IsId ? "id" : column.Model.Type.ToString().ToLowerInvariant(),
        _ => column.Kind.ToString().ToLowerInvariant(),
    };

    private static string ReadName(string text, ref int at, string field, string expected)
    {
        var start = at;
        if (at < text.Length && text[at] is >= 'a' and <= 'z')
        {
            at++;
            while (at < text.Length && (text[at] is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
            {
                at++;
            }
        }

        var name = text[start..at];
        if (name.Length == 0 || !SqlText.IsName(name))
        {
            throw Syntax(field, start, $"Expected {expected}: a lowercase name of 1 to 63 letters, digits and underscores, starting with a letter.");
        }

        return name;
    }

    private static string ReadScalar(string text, ref int at)
    {
        var start = at;
        if (at < text.Length && text[at] == '"')
        {
            at++;
            var value = new StringBuilder();
            while (true)
            {
                if (at >= text.Length)
                {
                    throw Syntax("filter", start, "A quoted value has no closing \".");
                }

                var c = text[at++];
                if (c == '"')
                {
                    return value.ToString();
                }

                if (c == '\\')
                {
                    if (at < text.Length && text[at] is '"' or '\\')
                    {
                        value.Append(text[at++]);
                        continue;
                    }

                    throw Syntax("filter", at - 1, "In a quoted value, \\ escapes only \" and \\.");
                }

                value.Append(c);
            }
        }

        while (at < text.Length && text[at] is not (',' or '(' or ')' or '"'))
        {
            at++;
        }

        if (at == start)
        {
            throw Syntax("filter", start, "Expected a value. Quote an empty value as \"\".");
        }

        if (at < text.Length && text[at] is '(' or '"')
        {
            throw Syntax("filter", at, "A bare value holds no ( ) or \"; put the value in double quotes.");
        }

        return text[start..at];
    }

    private static void Expect(string text, ref int at, char expected, string field, string what)
    {
        if (at >= text.Length || text[at] != expected)
        {
            throw Syntax(field, at, $"Expected {what}.");
        }

        at++;
    }

    private static ApiException Syntax(string field, int at, string message)
    {
        var detail = $"{field} does not parse at position {at + 1}: {message}";
        return new ApiException(PlatformErrors.ValidationFailed, detail, errors: [new FieldError("query", field, "invalid_value", detail)]);
    }

    private static ApiException Invalid(string field, string code, string message) =>
        new(PlatformErrors.ValidationFailed, message, errors: [new FieldError("query", field, code, message)]);

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";
}

/// <summary>Collects the failures of checking a query against a table, so the answer lists every one.</summary>
internal sealed class QueryFailures
{
    private readonly List<FieldError> _unknown = [];
    private readonly List<FieldError> _invalid = [];
    private string? _hint;

    public void Unknown(string field, RowTable table, string column)
    {
        _unknown.Add(new FieldError("query", field, "not_found", $"The table {table.Name} has no column '{column}'."));
        _hint ??= table.HintFor(column);
    }

    public void Invalid(string field, string code, string detail) => _invalid.Add(new FieldError("query", field, code, detail));

    /// <summary>The unknown columns so far (a server transaction moves them under its step, spec 0038).</summary>
    public IReadOnlyList<FieldError> UnknownColumns => _unknown;

    /// <summary>The other failures so far.</summary>
    public IReadOnlyList<FieldError> InvalidValues => _invalid;

    /// <summary>The closest column for the first unknown one.</summary>
    public string? Hint => _hint;

    /// <summary>Throws <c>db.column_not_found</c> for any unknown column, else <c>request.validation_failed</c> for any other failure.</summary>
    public void ThrowIfAny()
    {
        if (_unknown.Count > 0)
        {
            throw new ApiException(DatabaseErrors.ColumnNotFound,
                _unknown.Count == 1 ? _unknown[0].Detail : $"{_unknown.Count} columns are not in the table.", _hint, _unknown);
        }

        if (_invalid.Count > 0)
        {
            throw RowErrors.Validation(_invalid);
        }
    }
}
