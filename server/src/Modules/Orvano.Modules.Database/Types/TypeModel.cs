using System.Text.Json;
using Orvano.Modules.Database.Schema;

namespace Orvano.Modules.Database.Types;

/// <summary>The kind of a column as the SDKs see it (spec 0036, AC-4): its type, with the system columns told apart.</summary>
internal enum TypeKind
{
    Text,
    Integer,
    Decimal,
    Boolean,
    Datetime,
    Json,
    Enum,
    File,
    Relation,
    Id,
    OwnerId,
}

/// <summary>One enum value and its Dart constant name.</summary>
internal sealed record TypeEnumValue(string Value, string Member);

/// <summary>A relation column the typed Dart builder can expand (AC-5).</summary>
/// <param name="Key">The wire key of the expansion: the column without <c>_id</c>.</param>
/// <param name="RowMember">The row's field for the expanded row.</param>
/// <param name="TableMember">The table class's relation getter.</param>
internal sealed record TypeExpansion(string Key, string RowMember, string TableMember);

/// <summary>One column with everything both writers need.</summary>
internal sealed record TypeColumn(
    string Name,
    TypeKind Kind,
    bool Required,
    bool HasDefault,
    string RowMember,
    string WriteMember,
    string TableMember,
    string? EnumType,
    IReadOnlyList<TypeEnumValue> Values,
    string? Target,
    TypeExpansion? Expansion)
{
    /// <summary>Whether a create may set it: every column but <c>id</c>, <c>created_at</c> and <c>updated_at</c>.</summary>
    public bool Insertable => Name is not ("id" or "created_at" or "updated_at");

    /// <summary>Whether a create must set it: <c>required</c> with no default (never <c>owner_id</c>).</summary>
    public bool InsertRequired => Insertable && Required && !HasDefault && Kind != TypeKind.OwnerId;

    /// <summary>Whether a row may hold <c>null</c> here.</summary>
    public bool Nullable => !Required;
}

/// <summary>One table with its claimed names.</summary>
internal sealed record TypeTable(string Name, string Row, string Insert, string Update, string TableClass, string TablesMember, IReadOnlyList<TypeColumn> Columns)
{
    public IEnumerable<TypeColumn> Insertable => Columns.Where(c => c.Insertable);
}

/// <summary>
/// The language neutral model both writers read (spec 0036, "Data model"): tables in ordinal name order, columns in the
/// document's order, and every name claimed once by AC-3's rules.
/// </summary>
internal sealed record TypeModel(int SchemaVersion, IReadOnlyList<TypeTable> Tables)
{
    public static TypeModel Build(int schemaVersion, SchemaDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var tables = document.Tables.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        var names = new HashSet<string>(tables.Select(t => t.Name), StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var tablesTaken = new HashSet<string>(StringComparer.Ordinal);
        var built = new List<TypeTable>(tables.Count);
        foreach (var table in tables)
        {
            built.Add(BuildTable(table, names, taken, tablesTaken));
        }

        return new TypeModel(schemaVersion, built);
    }

    private static TypeTable BuildTable(TableModel table, HashSet<string> tableNames, HashSet<string> taken, HashSet<string> tablesTaken)
    {
        var baseName = TypeNames.Pascal(table.Name, singular: true);
        var pascalTable = TypeNames.Pascal(table.Name, singular: false);
        string row;
        if (!taken.Contains(baseName) && !TypeNames.ReservedTypes.Contains(baseName))
        {
            row = baseName;
        }
        else if (!taken.Contains(pascalTable + "Row") && !TypeNames.ReservedTypes.Contains(pascalTable + "Row"))
        {
            row = pascalTable + "Row";
        }
        else
        {
            row = TypeNames.NextFree(baseName, n => taken.Contains(n) || TypeNames.ReservedTypes.Contains(n));
        }

        taken.Add(row);
        var insert = TypeNames.ClaimType(row + "Insert", taken);
        var update = TypeNames.ClaimType(row + "Update", taken);
        var tableClass = TypeNames.ClaimType(pascalTable + "Table", taken);
        var tablesMember = TypeNames.ClaimMember(TypeNames.Camel(table.Name), TypeNames.TablesMembers, tablesTaken);

        var rowTaken = new HashSet<string>(StringComparer.Ordinal);
        var writeTaken = new HashSet<string>(StringComparer.Ordinal);
        var tableTaken = new HashSet<string>(StringComparer.Ordinal);
        var columnNames = new HashSet<string>(table.Columns.Select(c => c.Name), StringComparer.Ordinal);
        var drafts = new List<(ColumnModel Source, TypeKind Kind, string Row, string Write, string Table, string? EnumType, List<TypeEnumValue> Values, string? Target)>();
        foreach (var column in table.Columns)
        {
            var kind = KindOf(column, tableNames);
            var camel = TypeNames.Camel(column.Name);
            var rowMember = TypeNames.ClaimMember(camel, TypeNames.RowMembers, rowTaken);
            var writeMember = TypeNames.ClaimMember(camel, TypeNames.WriteMembers, writeTaken);
            var tableMember = TypeNames.ClaimMember(camel, TypeNames.TableMembers, tableTaken);
            string? enumType = null;
            var values = new List<TypeEnumValue>();
            if (kind == TypeKind.Enum)
            {
                enumType = TypeNames.ClaimType(row + TypeNames.Pascal(column.Name, singular: false), taken);
                var valueTaken = new HashSet<string>(StringComparer.Ordinal);
                foreach (var value in column.Values ?? [])
                {
                    values.Add(new TypeEnumValue(value, TypeNames.ClaimMember(TypeNames.EnumMember(value), TypeNames.EnumMembers, valueTaken)));
                }
            }

            drafts.Add((column, kind, rowMember, writeMember, tableMember, enumType, values, kind == TypeKind.Relation ? column.References : null));
        }

        var columns = new List<TypeColumn>(drafts.Count);
        foreach (var draft in drafts)
        {
            TypeExpansion? expansion = null;
            if (draft.Kind == TypeKind.Relation && draft.Source.Name.Length > 3 && draft.Source.Name.EndsWith("_id", StringComparison.Ordinal))
            {
                var key = draft.Source.Name[..^3];
                var camel = TypeNames.Camel(key);
                if (camel.Length > 0 && !columnNames.Contains(key) && !rowTaken.Contains(camel) && !TypeNames.RowMembers.Contains(camel))
                {
                    rowTaken.Add(camel);
                    expansion = new TypeExpansion(key, camel, TypeNames.ClaimMember(camel, TypeNames.TableMembers, tableTaken));
                }
            }

            columns.Add(new TypeColumn(draft.Source.Name, draft.Kind, draft.Source.Required, HasDefault(draft.Source.Default), draft.Row, draft.Write,
                draft.Table, draft.EnumType, draft.Values, draft.Target, expansion));
        }

        return new TypeTable(table.Name, row, insert, update, tableClass, tablesMember, columns);
    }

    private static TypeKind KindOf(ColumnModel column, HashSet<string> tableNames) => column.Type switch
    {
        ColumnType.Uuid => column.Name == "owner_id" ? TypeKind.OwnerId : TypeKind.Id,
        ColumnType.Text => TypeKind.Text,
        ColumnType.Integer => TypeKind.Integer,
        ColumnType.Decimal => TypeKind.Decimal,
        ColumnType.Boolean => TypeKind.Boolean,
        ColumnType.Datetime => TypeKind.Datetime,
        ColumnType.Json => TypeKind.Json,
        ColumnType.Enum => TypeKind.Enum,
        ColumnType.File => TypeKind.File,
        ColumnType.Relation => column.References is { } target && tableNames.Contains(target) ? TypeKind.Relation : TypeKind.Id,
        _ => throw new InvalidOperationException($"The column type {column.Type} has no type kind."),
    };

    private static bool HasDefault(JsonElement? value) => value is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };
}
