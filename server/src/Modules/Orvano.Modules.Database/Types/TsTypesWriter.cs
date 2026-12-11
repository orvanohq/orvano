using System.Globalization;
using System.Text;

namespace Orvano.Modules.Database.Types;

/// <summary>
/// Writes <c>orvano-types.ts</c> (spec 0036, AC-4): no import, a <c>Json</c> type, the <c>Database</c> type the SDK's
/// <c>createClient&lt;Database&gt;</c> reads, and the per table aliases. Keys keep the wire names.
/// </summary>
internal static class TsTypesWriter
{
    public const string FileName = "orvano-types.ts";

    public static string Write(TypeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var text = new StringBuilder();
        Line(text, TypesHeader.For("ts", model.SchemaVersion));
        Line(text);
        Line(text, "/** Any JSON value, as a `json` column holds it. */");
        Line(text, "export type Json = string | number | boolean | null | Json[] | { [key: string]: Json };");
        Line(text);
        // Only a schema with a file column needs it, so a schema without one keeps its earlier output (spec 0036, AC-16).
        if (model.Tables.Any(table => table.Columns.Any(column => column.Kind == TypeKind.File)))
        {
            Line(text, "/** A file column's value as a row answers it (spec 0051): `url` works with no credential until `expires_at`, or is `null`. */");
            Line(text, "export type OrvanoFileLink = { id: string; url: string | null; expires_at: string | null };");
            Line(text);
        }

        Line(text, "/** The project's tables: pass it to `createClient<Database>(...)`. */");
        Line(text, "export type Database = {");
        if (model.Tables.Count == 0)
        {
            Line(text, "  tables: {};");
        }
        else
        {
            Line(text, "  tables: {");
            foreach (var table in model.Tables)
            {
                WriteTable(text, table);
            }

            Line(text, "  };");
        }

        Line(text, "};");
        foreach (var table in model.Tables)
        {
            var path = $"Database[\"tables\"][\"{table.Name}\"]";
            Line(text);
            Line(text, $"/** A row of `{table.Name}`. */");
            Line(text, $"export type {table.Row} = {path}[\"row\"];");
            Line(text, $"/** The values that create a row of `{table.Name}`. */");
            Line(text, $"export type {table.Insert} = {path}[\"insert\"];");
            Line(text, $"/** The values that update a row of `{table.Name}`. */");
            Line(text, $"export type {table.Update} = {path}[\"update\"];");
            foreach (var column in table.Columns.Where(c => c.EnumType is not null))
            {
                Line(text, $"/** A value of `{table.Name}.{column.Name}`. */");
                Line(text, $"export type {column.EnumType} = NonNullable<{table.Row}[\"{column.Name}\"]>;");
            }
        }

        return text.ToString();
    }

    private static void WriteTable(StringBuilder text, TypeTable table)
    {
        Line(text, $"    {table.Name}: {{");
        Members(text, "row", table.Columns.Select(c => $"{c.Name}: {RowTypeOf(c)}{(c.Nullable ? " | null" : "")};"));
        Members(text, "insert", table.Insertable.Select(c =>
            $"{c.Name}{(c.InsertRequired ? "" : "?")}: {TypeOf(c)}{(c.Nullable ? " | null" : "")};"));
        Members(text, "update", table.Insertable.Select(c => $"{c.Name}?: {TypeOf(c)}{(c.Nullable ? " | null" : "")};"));
        Members(text, "columns", table.Columns.Select(c => $"{c.Name}: \"{KindName(c.Kind)}\";"));
        Members(text, "relations", table.Columns.Where(c => c.Kind == TypeKind.Relation).Select(c => $"{c.Name}: \"{c.Target}\";"));
        Line(text, "    };");
    }

    private static void Members(StringBuilder text, string name, IEnumerable<string> members)
    {
        var list = members.ToList();
        if (list.Count == 0)
        {
            Line(text, $"      {name}: {{}};");
            return;
        }

        Line(text, $"      {name}: {{");
        foreach (var member in list)
        {
            Line(text, "        " + member);
        }

        Line(text, "      };");
    }

    /// <summary>A row answers a file column as its link object (spec 0051, AC-15); a write sends the <c>fil_</c> ID text.</summary>
    private static string RowTypeOf(TypeColumn column) => column.Kind == TypeKind.File ? "OrvanoFileLink" : TypeOf(column);

    private static string TypeOf(TypeColumn column) => column.Kind switch
    {
        TypeKind.Enum => string.Join(" | ", column.Values.Select(v => TypeStrings.Ts(v.Value))),
        TypeKind.Integer => "number",
        TypeKind.Boolean => "boolean",
        TypeKind.Json => "Json",
        _ => "string",
    };

    /// <summary>The kind as the SDK reads it from <c>columns</c>.</summary>
    public static string KindName(TypeKind kind) => kind switch
    {
        TypeKind.Text => "text",
        TypeKind.Integer => "integer",
        TypeKind.Decimal => "decimal",
        TypeKind.Boolean => "boolean",
        TypeKind.Datetime => "datetime",
        TypeKind.Json => "json",
        TypeKind.Enum => "enum",
        TypeKind.File => "file",
        TypeKind.Relation => "relation",
        TypeKind.Id => "id",
        TypeKind.OwnerId => "owner_id",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a type kind."),
    };

    private static void Line(StringBuilder text, string line = "") => text.Append(line).Append('\n');
}

/// <summary>The first line of every generated file (AC-2).</summary>
internal static class TypesHeader
{
    /// <summary>The shape the SDKs read; it changes only with a spec.</summary>
    public const int Format = 1;

    public static string For(string lang, int schemaVersion) => string.Create(CultureInfo.InvariantCulture,
        $"// Generated by `orvano types --lang {lang}` (format {Format}) from schema version {schemaVersion}. Do not edit: run it again after a migration.");
}
