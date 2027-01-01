using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Changes;

/// <summary>
/// The shape check of a migration (spec 0028, AC-10, "Operations"): everything that can be judged without the schema.
/// Every failure is collected, up to <see cref="MaxErrors"/>, each naming its field (<c>operations[2].column</c>).
/// </summary>
internal static partial class OperationValidator
{
    public const int MaxErrors = 100;
    public const int MaxOperations = 500;
    public const int MaxDescription = 200;
    public const int MaxIndexColumns = 8;
    public const int MaxEnumValues = 100;

    private static readonly HashSet<string> ReservedTables = new(StringComparer.Ordinal) { "tables", "migrations", "schema", "transactions", "types", "sql", "backups", "restores" };
    private static readonly HashSet<string> ReservedColumns = new(StringComparer.Ordinal) { "id", "created_at", "updated_at", "owner_id" };

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        [OperationTypes.CreateTable] = ["table"],
        [OperationTypes.RenameTable] = ["table", "new_name"],
        [OperationTypes.DropTable] = ["table"],
        [OperationTypes.AddColumn] = ["table", "column", "column_type", "required", "default", "values", "references", "on_delete", "unique", "bucket", "on_row_delete"],
        [OperationTypes.RenameColumn] = ["table", "column", "new_name"],
        [OperationTypes.AlterColumn] = ["table", "column", "required", "default", "drop_default", "values", "on_delete", "bucket", "on_row_delete"],
        [OperationTypes.DropColumn] = ["table", "column"],
        [OperationTypes.CreateIndex] = ["table", "columns", "unique"],
        [OperationTypes.DropIndex] = ["table", "index"],
        [OperationTypes.SetRules] = ["table", "rules"],
    };

    /// <summary>Checks the request's shape; an empty list means it may go to the planner.</summary>
    public static List<FieldError> Validate(string? description, IReadOnlyList<MigrationOperation>? operations)
    {
        var errors = new List<FieldError>();
        if (description is not null && (description.Length is 0 or > MaxDescription))
        {
            Add(errors, "description", "too_long", $"The description is 1 to {MaxDescription} characters.");
        }

        if (operations is null || operations.Count == 0)
        {
            Add(errors, "operations", "required", "Send at least one operation.");
            return errors;
        }

        if (operations.Count > MaxOperations)
        {
            Add(errors, "operations", "too_long", $"A migration holds at most {MaxOperations} operations.");
            return errors;
        }

        for (var i = 0; i < operations.Count && errors.Count < MaxErrors; i++)
        {
            Check(errors, $"operations[{i}]", operations[i]);
        }

        return errors.Count > MaxErrors ? errors.GetRange(0, MaxErrors) : errors;
    }

    /// <summary>Whether a name is reserved for a new table (spec 0028, "Operations").</summary>
    public static bool IsReservedTable(string name) => ReservedTables.Contains(name) || HasReservedPrefix(name);

    /// <summary>Whether a name is reserved for a new column.</summary>
    public static bool IsReservedColumn(string name) => ReservedColumns.Contains(name) || HasReservedPrefix(name);

    private static void Check(List<FieldError> errors, string path, MigrationOperation? operation)
    {
        if (operation is null)
        {
            Add(errors, path, "required", "An operation cannot be null.");
            return;
        }

        if (!Allowed.TryGetValue(operation.Type, out var allowed))
        {
            Add(errors, path + ".type", "invalid_value", "The type is one of " + string.Join(", ", OperationTypes.All) + ".");
            return;
        }

        foreach (var (name, set) in Fields(operation))
        {
            if (set && !allowed.Contains(name))
            {
                Add(errors, $"{path}.{name}", "invalid", $"A {operation.Type} operation does not take {name}; leave it out.");
            }
        }

        Name(errors, path + ".table", operation.Table, required: true);
        switch (operation.Type)
        {
            case OperationTypes.CreateTable:
                Reserved(errors, path + ".table", operation.Table, table: true);
                break;
            case OperationTypes.RenameTable:
                if (Name(errors, path + ".new_name", operation.NewName, required: true))
                {
                    Reserved(errors, path + ".new_name", operation.NewName, table: true);
                }

                break;
            case OperationTypes.AddColumn:
                if (Name(errors, path + ".column", operation.Column, required: true))
                {
                    Reserved(errors, path + ".column", operation.Column, table: false);
                }

                CheckAddColumn(errors, path, operation);
                break;
            case OperationTypes.RenameColumn:
                Name(errors, path + ".column", operation.Column, required: true);
                if (Name(errors, path + ".new_name", operation.NewName, required: true))
                {
                    Reserved(errors, path + ".new_name", operation.NewName, table: false);
                }

                break;
            case OperationTypes.AlterColumn:
                Name(errors, path + ".column", operation.Column, required: true);
                CheckAlterColumn(errors, path, operation);
                break;
            case OperationTypes.DropColumn:
                Name(errors, path + ".column", operation.Column, required: true);
                break;
            case OperationTypes.CreateIndex:
                CheckIndexColumns(errors, path, operation.Columns);
                break;
            case OperationTypes.DropIndex:
                Name(errors, path + ".index", operation.Index, required: true);
                break;
            case OperationTypes.SetRules:
                CheckRules(errors, path + ".rules", operation.Rules);
                break;
        }
    }

    // Spec 0030, AC-2: every principal parses, none repeats, at most 50 per list, and at least one list is sent.
    private static void CheckRules(List<FieldError> errors, string path, TableRulesChange? rules)
    {
        if (rules is null || (rules.Read is null && rules.Create is null && rules.Update is null && rules.Delete is null))
        {
            Add(errors, path, "required", "Send rules with at least one of read, create, update or delete.");
            return;
        }

        foreach (var (name, list) in new[] { ("read", rules.Read), ("create", rules.Create), ("update", rules.Update), ("delete", rules.Delete) })
        {
            if (list is null)
            {
                continue;
            }

            if (list.Count > Principal.MaxPerList)
            {
                Add(errors, $"{path}.{name}", "too_long", $"A rule lists at most {Principal.MaxPerList} principals.");
                continue;
            }

            var seen = new HashSet<Principal>();
            for (var i = 0; i < list.Count; i++)
            {
                if (!Principal.TryParse(list[i], out var principal, out var error))
                {
                    Add(errors, $"{path}.{name}[{i}]", "invalid_value", error);
                }
                else if (!seen.Add(principal))
                {
                    Add(errors, $"{path}.{name}[{i}]", "duplicate", $"The principal '{principal}' is listed twice.");
                }
            }
        }
    }

    private static void CheckAddColumn(List<FieldError> errors, string path, MigrationOperation operation)
    {
        if (operation.ColumnType is null)
        {
            Add(errors, path + ".column_type", "required", "Send the column_type.");
            return;
        }

        if (!ColumnTypes.TryParse(operation.ColumnType, out var type))
        {
            Add(errors, path + ".column_type", "invalid_value", "The column_type is one of " + string.Join(", ", ColumnTypes.Names) + ".");
            return;
        }

        if (type == ColumnType.Enum)
        {
            if (operation.Values is null)
            {
                Add(errors, path + ".values", "required", "An enum column needs its values.");
            }
            else
            {
                CheckValues(errors, path, operation.Values);
            }
        }
        else if (operation.Values is not null)
        {
            Add(errors, path + ".values", "invalid", "Only an enum column takes values.");
        }

        if (type == ColumnType.Relation)
        {
            Name(errors, path + ".references", operation.References, required: true);
            OnDeleteName(errors, path, operation.OnDelete);
        }
        else
        {
            if (operation.References is not null)
            {
                Add(errors, path + ".references", "invalid", "Only a relation column takes references.");
            }

            if (operation.OnDelete is not null)
            {
                Add(errors, path + ".on_delete", "invalid", "Only a relation column takes on_delete.");
            }
        }

        if (type == ColumnType.File)
        {
            if (operation.Bucket is null)
            {
                Add(errors, path + ".bucket", "required", "A file column names the bucket its files live in.");
            }
            else
            {
                BucketName(errors, path, operation.Bucket);
            }

            OnRowDeleteName(errors, path, operation.OnRowDelete);
        }
        else
        {
            if (operation.Bucket is not null)
            {
                Add(errors, path + ".bucket", "invalid", "Only a file column takes bucket.");
            }

            if (operation.OnRowDelete is not null)
            {
                Add(errors, path + ".on_row_delete", "invalid", "Only a file column takes on_row_delete.");
            }
        }

        if (operation.Default is { } value)
        {
            if (type is ColumnType.File or ColumnType.Relation)
            {
                Add(errors, path + ".default", "invalid", "File and relation columns take no default.");
            }
            else if (!DefaultValues.TryParse(type, value, out _, out var code, out var detail))
            {
                Add(errors, path + ".default", code, detail);
            }
        }
    }

    private static void CheckAlterColumn(List<FieldError> errors, string path, MigrationOperation operation)
    {
        if (operation.Required is null && operation.Default is null && operation.DropDefault is null && operation.Values is null && operation.OnDelete is null
            && operation.Bucket is null && operation.OnRowDelete is null)
        {
            Add(errors, path, "required", "An alter_column operation changes at least one of required, default, drop_default, values, on_delete, bucket or on_row_delete.");
        }

        if (operation.Default is not null && operation.DropDefault is not null)
        {
            Add(errors, path + ".drop_default", "invalid", "Send default to set one, or drop_default to remove it, not both.");
        }

        if (operation.DropDefault is false)
        {
            Add(errors, path + ".drop_default", "invalid_value", "drop_default is true, or left out.");
        }

        if (operation.Values is not null)
        {
            CheckValues(errors, path, operation.Values);
        }

        if (operation.OnDelete is not null)
        {
            OnDeleteName(errors, path, operation.OnDelete);
        }

        if (operation.Bucket is not null)
        {
            BucketName(errors, path, operation.Bucket);
        }

        OnRowDeleteName(errors, path, operation.OnRowDelete);
    }

    // Spec 0051: a bucket name by spec 0041's rule (the reserved name buckets never names a bucket).
    private static void BucketName(List<FieldError> errors, string path, string bucket)
    {
        if (!BucketNameRule().IsMatch(bucket) || bucket == "buckets")
        {
            Add(errors, path + ".bucket", "invalid_format", "A bucket name is 1 to 63 lowercase letters, digits, dashes or underscores, starting with a letter or digit.");
        }
    }

    private static void OnRowDeleteName(List<FieldError> errors, string path, string? onRowDelete)
    {
        if (onRowDelete is not null && !ColumnTypes.TryParseOnRowDelete(onRowDelete, out _))
        {
            Add(errors, path + ".on_row_delete", "invalid_value", "on_row_delete is keep or delete.");
        }
    }

    private static void CheckValues(List<FieldError> errors, string path, IReadOnlyList<string> values)
    {
        if (values.Count is 0 or > MaxEnumValues)
        {
            Add(errors, path + ".values", "too_long", $"An enum has 1 to {MaxEnumValues} values.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (value is null || !EnumValue().IsMatch(value))
            {
                Add(errors, $"{path}.values[{i}]", "invalid_format",
                    "An enum value is 1 to 63 letters, digits, spaces, dots, dashes or underscores, and does not start with a space, dot or dash.");
            }
            else if (!seen.Add(value))
            {
                Add(errors, $"{path}.values[{i}]", "duplicate", $"The value '{value}' is listed twice.");
            }
        }
    }

    private static void CheckIndexColumns(List<FieldError> errors, string path, IReadOnlyList<string>? columns)
    {
        if (columns is null || columns.Count == 0)
        {
            Add(errors, path + ".columns", "required", "An index has at least one column.");
            return;
        }

        if (columns.Count > MaxIndexColumns)
        {
            Add(errors, path + ".columns", "too_long", $"An index has at most {MaxIndexColumns} columns.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Count; i++)
        {
            if (Name(errors, $"{path}.columns[{i}]", columns[i], required: true) && !seen.Add(columns[i]))
            {
                Add(errors, $"{path}.columns[{i}]", "duplicate", $"The column '{columns[i]}' is listed twice.");
            }
        }
    }

    private static void OnDeleteName(List<FieldError> errors, string path, string? onDelete)
    {
        if (onDelete is not null && !ColumnTypes.TryParseOnDelete(onDelete, out _))
        {
            Add(errors, path + ".on_delete", "invalid_value", "on_delete is restrict, cascade or set_null.");
        }
    }

    private static bool Name(List<FieldError> errors, string field, string? value, bool required)
    {
        if (value is null)
        {
            if (required)
            {
                Add(errors, field, "required", "Send this name.");
            }

            return false;
        }

        if (!SqlText.IsName(value))
        {
            Add(errors, field, "invalid_format", "A name is 1 to 63 lowercase letters, digits or underscores, starting with a letter.");
            return false;
        }

        return true;
    }

    private static void Reserved(List<FieldError> errors, string field, string? name, bool table)
    {
        if (name is null || !SqlText.IsName(name))
        {
            return;
        }

        if (table ? IsReservedTable(name) : IsReservedColumn(name))
        {
            Add(errors, field, "reserved_name", table
                ? "Orvano uses this name: tables, migrations, schema, transactions and types, and names starting with orvano_ or pg_, are reserved."
                : "Orvano makes id, created_at, updated_at and owner_id itself, and names starting with orvano_ or pg_ are reserved.");
        }
    }

    private static bool HasReservedPrefix(string name) =>
        name.StartsWith("orvano_", StringComparison.Ordinal) || name.StartsWith("pg_", StringComparison.Ordinal);

    private static IEnumerable<(string Name, bool Set)> Fields(MigrationOperation operation) =>
    [
        ("table", operation.Table is not null),
        ("new_name", operation.NewName is not null),
        ("column", operation.Column is not null),
        ("column_type", operation.ColumnType is not null),
        ("required", operation.Required is not null),
        ("default", operation.Default is { ValueKind: not JsonValueKind.Undefined }),
        ("drop_default", operation.DropDefault is not null),
        ("values", operation.Values is not null),
        ("references", operation.References is not null),
        ("on_delete", operation.OnDelete is not null),
        ("unique", operation.Unique is not null),
        ("columns", operation.Columns is not null),
        ("index", operation.Index is not null),
        ("rules", operation.Rules is not null),
        ("bucket", operation.Bucket is not null),
        ("on_row_delete", operation.OnRowDelete is not null),
    ];

    private static void Add(List<FieldError> errors, string field, string code, string detail)
    {
        if (errors.Count <= MaxErrors)
        {
            errors.Add(new FieldError("body", field, code, detail));
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_ .-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnumValue();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNameRule();
}
