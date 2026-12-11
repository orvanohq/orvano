using System.Text.Json;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Channels;

/// <summary>
/// A table subscription's filter (spec 0042, AC-5): 1 to 8 columns, each of which must equal its value on the row
/// (AND). It only narrows what the permission check already allowed.
/// </summary>
internal sealed class RowFilter
{
    public const int MaxColumns = 8;

    private readonly IReadOnlyList<Condition> _conditions;

    private RowFilter(IReadOnlyList<Condition> conditions) => _conditions = conditions;

    /// <summary>The columns the filter names, for a check after the table changes.</summary>
    public IEnumerable<string> Columns => _conditions.Select(c => c.Column);

    /// <summary>Whether every condition holds on <paramref name="row"/>.</summary>
    public bool Matches(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var condition in _conditions)
        {
            if (!condition.Matches(row.TryGetProperty(condition.Column, out var value) ? value : default))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the filter still fits the table's columns after a migration.</summary>
    public bool FitsTable(IReadOnlyDictionary<string, ColumnSummary> fields) =>
        _conditions.All(c => fields.TryGetValue(c.Column, out var field) && field.Type == c.ColumnType
            && (c.Kind != ValueKind.Null || !field.Required)
            && (c.Kind != ValueKind.Enum || field.Values.Contains(c.Text!, StringComparer.Ordinal)));

    /// <summary>Reads a filter object against the table's columns, or names the column it refuses.</summary>
    public static RowFilter? TryRead(JsonElement filter, IReadOnlyDictionary<string, ColumnSummary> fields, out string? field, out string? problem)
    {
        field = null;
        problem = null;
        if (filter.ValueKind != JsonValueKind.Object)
        {
            problem = "filter must be a JSON object of column names and values.";
            return null;
        }

        var conditions = new List<Condition>();
        foreach (var property in filter.EnumerateObject())
        {
            field = property.Name;
            if (conditions.Count == MaxColumns)
            {
                problem = $"A filter names at most {MaxColumns} columns.";
                return null;
            }

            if (conditions.Any(c => c.Column == property.Name))
            {
                problem = $"The column {property.Name} appears twice.";
                return null;
            }

            if (!fields.TryGetValue(property.Name, out var column))
            {
                problem = $"The table has no column {property.Name}.";
                return null;
            }

            var condition = Read(column, property.Value, out problem);
            if (condition is null)
            {
                return null;
            }

            conditions.Add(condition);
        }

        field = null;
        if (conditions.Count == 0)
        {
            problem = "A filter names at least one column; leave it out to receive every row you may read.";
            return null;
        }

        return new RowFilter(conditions);
    }

    private static Condition? Read(ColumnSummary column, JsonElement value, out string? problem)
    {
        problem = null;
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (column.Required || !Filterable(column.Type))
            {
                problem = column.Required
                    ? $"{column.Name} is required, so it is never null."
                    : $"A {column.Type} column cannot be filtered on.";
                return null;
            }

            return new Condition(column.Name, column.Type, ValueKind.Null, null, 0, false, Guid.Empty);
        }

        switch (column.Type)
        {
            case "text" when value.ValueKind == JsonValueKind.String:
                return new Condition(column.Name, column.Type, ValueKind.Text, value.GetString(), 0, false, Guid.Empty);
            case "enum" when value.ValueKind == JsonValueKind.String:
                var text = value.GetString()!;
                if (!column.Values.Contains(text, StringComparer.Ordinal))
                {
                    problem = $"{text} is not one of the values of {column.Name}.";
                    return null;
                }

                return new Condition(column.Name, column.Type, ValueKind.Enum, text, 0, false, Guid.Empty);
            case "integer" when value.ValueKind == JsonValueKind.Number:
                var raw = value.GetRawText();
                if (raw.Contains('.', StringComparison.Ordinal) || raw.Contains('e', StringComparison.OrdinalIgnoreCase) || !value.TryGetInt64(out var number))
                {
                    problem = $"{column.Name} takes a whole number within 64 bits, with no fraction or exponent.";
                    return null;
                }

                return new Condition(column.Name, column.Type, ValueKind.Integer, null, number, false, Guid.Empty);
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                return new Condition(column.Name, column.Type, ValueKind.Boolean, null, 0, value.GetBoolean(), Guid.Empty);
            // Spec 0051, AC-7: a file column's value is its fil_ ID.
            case "file" when value.ValueKind == JsonValueKind.String && FileId.TryParse(value.GetString(), null, out var file):
                return new Condition(column.Name, column.Type, ValueKind.File, null, 0, false, file.Value);
            case "relation" or "id" when value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var uuid):
                return new Condition(column.Name, column.Type, ValueKind.Uuid, null, 0, false, uuid);
            case "owner_id" when value.ValueKind == JsonValueKind.String && UserId.TryParse(value.GetString(), null, out var user):
                return new Condition(column.Name, column.Type, ValueKind.Owner, null, 0, false, user.Value);
            default:
                problem = Filterable(column.Type)
                    ? $"The value of {column.Name} is not a {Describe(column.Type)}."
                    : $"A {column.Type} column cannot be filtered on; filter on text, enum, integer, boolean, relation, file, id or owner_id.";
                return null;
        }
    }

    private static bool Filterable(string type) => type is "text" or "enum" or "integer" or "boolean" or "relation" or "file" or "id" or "owner_id";

    private static string Describe(string type) => type switch
    {
        "text" or "enum" => "string",
        "integer" => "whole number",
        "boolean" => "boolean",
        "owner_id" => "usr_ ID",
        "file" => "fil_ ID",
        _ => "UUID string",
    };

    private enum ValueKind
    {
        Null,
        Text,
        Enum,
        Integer,
        Boolean,
        Uuid,
        Owner,
        File,
    }

    private sealed record Condition(string Column, string ColumnType, ValueKind Kind, string? Text, long Number, bool Flag, Guid Uuid)
    {
        public bool Matches(JsonElement value) => Kind switch
        {
            ValueKind.Null => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null,
            ValueKind.Text or ValueKind.Enum => value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), Text, StringComparison.Ordinal),
            ValueKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number == Number,
            ValueKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() == Flag,
            ValueKind.Uuid => value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var uuid) && uuid == Uuid,
            ValueKind.Owner => value.ValueKind == JsonValueKind.String && UserId.TryParse(value.GetString(), null, out var user) && user.Value == Uuid,
            // An event written before spec 0051 holds the plain UUID text; both forms match by their UUID.
            ValueKind.File => value.ValueKind == JsonValueKind.String
                && (FileId.TryParse(value.GetString(), null, out var file) ? file.Value == Uuid : Guid.TryParseExact(value.GetString(), "D", out var plain) && plain == Uuid),
            _ => false,
        };
    }
}
