using System.Text;

namespace Orvano.Modules.Database.Types;

/// <summary>
/// Writes <c>orvano_types.dart</c> (spec 0036, AC-5): the <c>Tables</c> class, and per table its enum extension
/// types, row class, insert and update classes and table class, for <c>orvano.db.table(Tables.posts)</c>.
/// </summary>
internal static class DartTypesWriter
{
    public const string FileName = "orvano_types.dart";

    public static string Write(TypeModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        model = model with { Tables = [.. model.Tables.Select(WithOverride)] };
        var text = new StringBuilder();
        Line(text, TypesHeader.For("dart", model.SchemaVersion));
        Line(text, "// ignore_for_file: type=lint, unused_import");
        Line(text);
        Line(text, "import 'package:orvano/orvano.dart';");
        Line(text);
        Line(text, "/// The project's tables, for `orvano.db.table(...)`.");
        if (model.Tables.Count == 0)
        {
            Line(text, "abstract final class Tables {}");
        }
        else
        {
            Line(text, "abstract final class Tables {");
            foreach (var table in model.Tables)
            {
                Line(text, $"  /// The `{table.Name}` table.");
                Line(text, $"  static const {table.TablesMember} = {table.TableClass}();");
            }

            Line(text, "}");
        }

        foreach (var table in model.Tables)
        {
            foreach (var column in table.Columns.Where(c => c.EnumType is not null))
            {
                WriteEnum(text, table, column);
            }

            WriteRow(text, table, model);
            WriteWrite(text, table, insert: true);
            WriteWrite(text, table, insert: false);
            WriteTable(text, table, model);
        }

        return text.ToString();
    }

    /// <summary>
    /// The table with every class member named <c>override</c> written <c>override$</c>: inside a class that declares
    /// it, <c>@override</c> would name the member instead of the annotation.
    /// </summary>
    private static TypeTable WithOverride(TypeTable table)
    {
        return table with
        {
            Columns = [.. table.Columns.Select(c => c with
            {
                RowMember = Escape(c.RowMember),
                WriteMember = Escape(c.WriteMember),
                TableMember = Escape(c.TableMember),
                Expansion = c.Expansion is { } e ? e with { RowMember = Escape(e.RowMember), TableMember = Escape(e.TableMember) } : null,
            })],
        };

        static string Escape(string member) => member == "override" ? "override$" : member;
    }

    private static void WriteEnum(StringBuilder text, TypeTable table, TypeColumn column)
    {
        Line(text);
        Line(text, $"/// A value of `{table.Name}.{column.Name}`. A value added by a later migration still decodes.");
        Line(text, $"extension type const {column.EnumType}(String value) {{");
        foreach (var value in column.Values)
        {
            Line(text, $"  static const {value.Member} = {column.EnumType}({TypeStrings.Dart(value.Value)});");
        }

        Line(text);
        Line(text, "  /// Every value the schema allowed when this file was generated.");
        Line(text, $"  static const values = <{column.EnumType}>[{string.Join(", ", column.Values.Select(v => v.Member))}];");
        Line(text, "}");
    }

    private static void WriteRow(StringBuilder text, TypeTable table, TypeModel model)
    {
        var expansions = table.Columns.Where(c => c.Expansion is not null).ToList();
        Line(text);
        Line(text, $"/// A row of `{table.Name}`.");
        Line(text, $"final class {table.Row} {{");
        Line(text, $"  /// Creates a row; [{table.Row}.fromJson] reads one the API answered.");
        if (table.Columns.Count == 0)
        {
            Line(text, $"  const {table.Row}();");
        }
        else
        {
            Line(text, $"  const {table.Row}({{");
            foreach (var column in table.Columns)
            {
                Line(text, $"    required this.{column.RowMember},");
            }

            foreach (var column in expansions)
            {
                Line(text, $"    this.{column.Expansion!.RowMember},");
            }

            Line(text, "  });");
        }

        Line(text);
        Line(text, $"  /// Reads a row as the API answers it. A missing nullable key reads as `null`; a missing or wrongly typed required key throws a [FormatException].");
        Line(text, $"  factory {table.Row}.fromJson(Map<String, Object?> json) => {table.Row}(");
        foreach (var column in table.Columns)
        {
            Line(text, $"        {column.RowMember}: {Read(table, column)},");
        }

        foreach (var column in expansions)
        {
            var target = model.Tables.First(t => t.Name == column.Target);
            Line(text, $"        {column.Expansion!.RowMember}: RowJson.rowOrNull(json, '{column.Expansion.Key}', {target.Row}.fromJson),");
        }

        Line(text, "      );");
        foreach (var column in table.Columns)
        {
            Line(text);
            Line(text, $"  /// `{table.Name}.{column.Name}`.");
            Line(text, $"  final {RowDartType(column)}{(column.Nullable || column.Kind == TypeKind.Json ? "?" : "")} {column.RowMember};");
        }

        foreach (var column in expansions)
        {
            var target = model.Tables.First(t => t.Name == column.Target);
            Line(text);
            Line(text, $"  /// The `{target.Name}` row `{column.Name}` points at, when the query expanded it.");
            Line(text, $"  final {target.Row}? {column.Expansion!.RowMember};");
        }

        Line(text);
        Line(text, "  /// The row as the API sends it.");
        Line(text, "  Map<String, Object?> toJson() => <String, Object?>{");
        foreach (var column in table.Columns)
        {
            Line(text, $"        '{column.Name}': {EncodeRow(column)},");
        }

        foreach (var column in expansions)
        {
            var member = column.Expansion!.RowMember;
            Line(text, $"        if ({member} != null) '{column.Expansion.Key}': {member}!.toJson(),");
        }

        Line(text, "      };");
        Line(text);
        Line(text, "  @override");
        var compared = table.Columns.Select(c => c.Kind == TypeKind.Json
                ? $"RowJson.jsonEquals(other.{c.RowMember}, {Own(c.RowMember)})"
                : $"other.{c.RowMember} == {Own(c.RowMember)}")
            .Concat(expansions.Select(c => $"other.{c.Expansion!.RowMember} == {Own(c.Expansion.RowMember)}"))
            .ToList();
        Line(text, $"  bool operator ==(Object other) => other is {table.Row}{string.Concat(compared.Select(c => " && " + c))};");
        Line(text);
        Line(text, "  @override");
        var hashed = table.Columns.Select(c => c.Kind == TypeKind.Json ? $"RowJson.jsonHash({c.RowMember})" : c.RowMember)
            .Concat(expansions.Select(c => c.Expansion!.RowMember));
        Line(text, $"  int get hashCode => Object.hashAll(<Object?>[{string.Join(", ", hashed)}]);");
        Line(text, "}");
    }

    /// <summary>A row's own field inside <c>operator ==</c>, whose parameter <c>other</c> hides a field of that name.</summary>
    private static string Own(string member) => member == "other" ? "this.other" : member;

    private static void WriteWrite(StringBuilder text, TypeTable table, bool insert)
    {
        var name = insert ? table.Insert : table.Update;
        var columns = table.Insertable.ToList();
        Line(text);
        Line(text, insert
            ? $"/// The values that create a row of `{table.Name}`. Only the fields given are sent; list a nullable column in `clear` to send `null`."
            : $"/// The values that update a row of `{table.Name}`. Only the fields given are sent; list a nullable column in `clear` to send `null`.");
        Line(text, $"final class {name} extends {(insert ? "RowInsert" : "RowUpdate")}<{table.Row}> {{");
        Line(text, $"  /// Creates the values.");
        Line(text, $"  const {name}({{");
        foreach (var column in columns)
        {
            Line(text, insert && column.InsertRequired ? $"    required this.{column.WriteMember}," : $"    this.{column.WriteMember},");
        }

        Line(text, "    super.clear,");
        Line(text, "  });");
        foreach (var column in columns)
        {
            var required = insert && column.InsertRequired;
            Line(text);
            Line(text, $"  /// `{table.Name}.{column.Name}`.");
            Line(text, $"  final {DartType(column)}{(required && column.Kind != TypeKind.Json ? "" : "?")} {column.WriteMember};");
        }

        Line(text);
        Line(text, "  @override");
        if (columns.Count == 0)
        {
            Line(text, "  Map<String, Object?> toJson() => RowJson.write(clear, <String, Object?>{});");
        }
        else
        {
            Line(text, "  Map<String, Object?> toJson() => RowJson.write(clear, <String, Object?>{");
            foreach (var column in columns)
            {
                if (insert && column.InsertRequired && column.Kind != TypeKind.Json)
                {
                    Line(text, $"        '{column.Name}': {Encode(column, column.WriteMember, nullable: false)},");
                }
                else if (column.Kind == TypeKind.Json && insert && column.InsertRequired)
                {
                    Line(text, $"        '{column.Name}': {column.WriteMember},");
                }
                else
                {
                    Line(text, $"        if ({column.WriteMember} != null) '{column.Name}': {Encode(column, column.WriteMember + "!", nullable: false)},");
                }
            }

            Line(text, "      });");
        }

        Line(text, "}");
    }

    private static void WriteTable(StringBuilder text, TypeTable table, TypeModel model)
    {
        Line(text);
        Line(text, $"/// The `{table.Name}` table: its columns for filters and order, and its relations for `expand`.");
        Line(text, $"final class {table.TableClass} extends OrvanoTable<{table.Row}, {table.Insert}, {table.Update}> {{");
        Line(text, $"  /// The table; use [Tables.{table.TablesMember}].");
        Line(text, $"  const {table.TableClass}() : super('{table.Name}');");
        foreach (var column in table.Columns)
        {
            var (cls, args) = ColumnClass(table, column);
            Line(text);
            Line(text, $"  /// `{table.Name}.{column.Name}`.");
            Line(text, $"  {cls}<{args}> get {column.TableMember} => const {cls}('{column.Name}', required: {(column.Required ? "true" : "false")});");
        }

        foreach (var column in table.Columns.Where(c => c.Expansion is not null))
        {
            var target = model.Tables.First(t => t.Name == column.Target);
            Line(text);
            Line(text, $"  /// Expands `{table.Name}.{column.Name}` into [{table.Row}.{column.Expansion!.RowMember}].");
            Line(text, $"  OrvanoRelation<{table.Row}, {target.Row}> get {column.Expansion.TableMember} => const OrvanoRelation('{column.Name}', '{column.Expansion.Key}', Tables.{target.TablesMember});");
        }

        Line(text);
        Line(text, "  @override");
        Line(text, $"  {table.Row} decode(Map<String, Object?> json) => {table.Row}.fromJson(json);");
        Line(text, "}");
    }

    private static (string Class, string Args) ColumnClass(TypeTable table, TypeColumn column) => column.Kind switch
    {
        TypeKind.Text => ("OrvanoTextColumn", table.Row),
        TypeKind.Json => ("OrvanoColumn", $"{table.Row}, Object?"),
        TypeKind.Boolean or TypeKind.OwnerId or TypeKind.File => ("OrvanoEqColumn", $"{table.Row}, {DartType(column)}"),
        _ => ("OrvanoCompareColumn", $"{table.Row}, {DartType(column)}"),
    };

    /// <summary>A row's field: a file column reads as its link (spec 0051, AC-15), a write takes the <c>fil_</c> ID text.</summary>
    private static string RowDartType(TypeColumn column) => column.Kind == TypeKind.File ? "OrvanoFileLink" : DartType(column);

    private static string EncodeRow(TypeColumn column) => column.Kind == TypeKind.File
        ? column.Nullable ? $"{column.RowMember}?.toJson()" : $"{column.RowMember}.toJson()"
        : Encode(column, column.RowMember, column.Nullable);

    private static string DartType(TypeColumn column) => column.Kind switch
    {
        TypeKind.Integer => "int",
        TypeKind.Boolean => "bool",
        TypeKind.Datetime => "DateTime",
        TypeKind.Json => "Object",
        TypeKind.Enum => column.EnumType!,
        _ => "String",
    };

    private static string Read(TypeTable table, TypeColumn column)
    {
        var args = $"json, '{table.Name}', '{column.Name}'";
        var orNull = column.Nullable ? "OrNull" : "";
        return column.Kind switch
        {
            TypeKind.Integer => $"RowJson.integer{orNull}({args})",
            TypeKind.Boolean => $"RowJson.boolean{orNull}({args})",
            TypeKind.Datetime => $"RowJson.dateTime{orNull}({args})",
            TypeKind.Json => column.Nullable ? $"json['{column.Name}']" : $"RowJson.value({args})",
            TypeKind.File => $"RowJson.fileLink{orNull}({args})",
            TypeKind.Enum => column.Nullable
                ? $"RowJson.stringOrNull({args}) as {column.EnumType}?"
                : $"{column.EnumType}(RowJson.string({args}))",
            _ => $"RowJson.string{orNull}({args})",
        };
    }

    private static string Encode(TypeColumn column, string member, bool nullable) => column.Kind switch
    {
        TypeKind.Datetime => nullable ? $"RowJson.encodeDateTimeOrNull({member})" : $"RowJson.encodeDateTime({member})",
        TypeKind.Enum => nullable ? $"{member}?.value" : $"{member}.value",
        _ => member,
    };

    private static void Line(StringBuilder text, string line = "") => text.Append(line).Append('\n');
}
