using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// What migration operations do, in plain words (spec 0104, AC-4 to AC-7): one line per operation, as the console's
/// change lines have it (spec 0034), and the tables a run leaves closed. Every text that comes from a file passes
/// <see cref="Printable"/>, so a migration somebody else wrote cannot write to your terminal.
/// </summary>
internal static class MigrationChanges
{
    /// <summary>The longest value (a default, an enum value, a name) a line shows.</summary>
    public const int MaxValueLength = 80;

    private const string Add = "+";
    private const string Change = "~";
    private const string Remove = "-";

    private static readonly string[] RuleActions = ["read", "create", "update", "delete"];

    /// <summary>One line per operation, in order.</summary>
    public static IReadOnlyList<ChangeLine> Lines(IEnumerable<JsonElement> operations) => [.. operations.Select(Line)];

    /// <summary>
    /// The lines of each file, in order. <paramref name="answered"/> is what the server's check answered for every
    /// operation of all files together, with the rule lists filled in; without it (or when it does not fit) the files speak.
    /// </summary>
    public static IReadOnlyList<PendingFile> Files(IReadOnlyList<FileState> pending, IReadOnlyList<JsonElement>? answered)
    {
        var use = answered is not null && answered.Count == pending.Sum(f => f.File.Operations.Count) ? answered : null;
        var files = new List<PendingFile>();
        var start = 0;
        foreach (var file in pending)
        {
            var count = file.File.Operations.Count;
            files.Add(new PendingFile(file.File.File, count, Lines(use is null ? file.File.Operations : use.Skip(start).Take(count))));
            start += count;
        }

        return files;
    }

    /// <summary>
    /// The tables these operations create and leave with nobody in any rule (AC-7), by their last name, sorted: app users
    /// and visitors get <c>404</c> <c>db.table_not_found</c> for them.
    /// </summary>
    public static IReadOnlyList<string> ClosedTables(IEnumerable<JsonElement> operations)
    {
        // Each table created here, with the actions somebody may do.
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            if (Text(operation, "table") is not { } table)
            {
                continue;
            }

            switch (Text(operation, "type"))
            {
                case "create_table":
                    tables[table] = new HashSet<string>(StringComparer.Ordinal);
                    break;
                case "rename_table" when Text(operation, "new_name") is { } name && tables.Remove(table, out var moved):
                    tables[name] = moved;
                    break;
                case "drop_table":
                    tables.Remove(table);
                    break;
                case "set_rules" when tables.TryGetValue(table, out var open):
                    foreach (var action in RuleActions)
                    {
                        if (Rule(operation, action) is not { } list)
                        {
                            continue;
                        }

                        if (list.Count > 0)
                        {
                            open.Add(action);
                        }
                        else
                        {
                            open.Remove(action);
                        }
                    }

                    break;
            }
        }

        return [.. tables.Where(t => t.Value.Count == 0).Select(t => Printable(t.Key)).Order(StringComparer.Ordinal)];
    }

    /// <summary>The sentence about closed tables, or none (AC-7).</summary>
    public static string? ClosedText(IReadOnlyList<string> closed)
    {
        if (closed.Count == 0)
        {
            return null;
        }

        var one = closed.Count == 1;
        return $"{string.Join(", ", closed)} {(one ? "has" : "have")} no rules, so {(one ? "it is" : "they are")} closed. Your app's users and visitors get 404 db.table_not_found, "
            + $"as if {(one ? "it" : "they")} did not exist; only a server key and the project's members reach {(one ? "it" : "them")}. "
            + $"Add a set_rules operation to open {(one ? "it" : "them")}: https://orvano.dev/docs/database/permissions/";
    }

    /// <summary>
    /// A text as one printable piece: control characters, line and paragraph separators and invisible format characters
    /// (such as the ones that turn the writing direction) become <c>\uXXXX</c>, and a long text is cut (AC-5).
    /// </summary>
    public static string Printable(string text)
    {
        var clean = new StringBuilder(Math.Min(text.Length, MaxValueLength + 1));
        var shown = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (shown++ == MaxValueLength)
            {
                return clean.Append('…').ToString();
            }

            clean.Append(Escape(rune));
        }

        return clean.ToString();
    }

    /// <summary>A longer text (a warning, an SQL statement) with <see cref="Escape"/> for each character, and not cut.</summary>
    public static string Clean(string text) => text.All(c => c is >= ' ' and <= '~') ? text : string.Concat(text.EnumerateRunes().Select(Escape));

    /// <summary>A log line, which may repeat what anyone sent, with <see cref="Escape"/> for each character but the tab, and not cut (spec 0031, AC-7).</summary>
    public static string CleanLog(string line) => string.Join('\t', line.Split('\t').Select(Clean));

    /// <summary>Why a run stops when names of tables or columns it drops are not confirmed.</summary>
    public static string NeedsNames(IEnumerable<string> names) =>
        $"These migrations drop data, so they need your confirmation: {string.Join(", ", names.Select(Printable))}.";

    /// <summary>One character as it may reach a terminal: itself, or <c>\uXXXX</c> when it is invisible or a control.</summary>
    public static string Escape(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
        or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        ? string.Create(CultureInfo.InvariantCulture, $"\\u{rune.Value:X4}")
        : rune.ToString();

    private static ChangeLine Line(JsonElement operation)
    {
        var type = Text(operation, "type") ?? "";
        var table = Name(operation, "table");
        var column = $"{table}.{Name(operation, "column")}";
        return type switch
        {
            "create_table" => new(Add, $"Create table {table}"),
            "rename_table" => new(Change, $"Rename table {table} to {Name(operation, "new_name")}"),
            "drop_table" => new(Remove, $"DROP table {table}: deletes every row in it"),
            "add_column" => new(Add, $"Add column {column}: {ColumnWords(operation)}"),
            "rename_column" => new(Change, $"Rename column {column} to {Name(operation, "new_name")}"),
            "alter_column" => new(Change, $"Change column {column}: {AlterWords(operation)}"),
            "drop_column" => new(Remove, $"DROP column {column}: deletes its value in every row"),
            "create_index" => new(Add, $"Add index on {table} ({string.Join(", ", List(operation, "columns") ?? [])}){(Flag(operation, "unique") == true ? ", unique" : "")}"),
            "drop_index" => new(Remove, $"Drop index {Name(operation, "index")}"),
            "set_rules" => new(Change, $"Set who may use {table}: {string.Join("; ", RuleActions.Select(a => $"{a}: {RuleWords(Rule(operation, a))}"))}"),
            _ => new(Change, $"{Printable(type)} on {table}"),
        };
    }

    private static string ColumnWords(JsonElement operation)
    {
        var parts = new List<string> { Name(operation, "column_type"), Flag(operation, "required") == true ? "required" : "optional" };
        if (Value(operation, "default") is { } value)
        {
            parts.Add($"default {value}");
        }

        if (Flag(operation, "unique") == true)
        {
            parts.Add("unique");
        }

        if (List(operation, "values") is { } values)
        {
            parts.Add($"one of {string.Join(", ", values)}");
        }

        if (Text(operation, "references") is { } target)
        {
            parts.Add($"points at {Printable(target)} (on delete: {OnDelete(operation) ?? "restrict"})");
        }

        if (Text(operation, "bucket") is { } bucket)
        {
            parts.Add($"file in bucket {Printable(bucket)} (on row delete: {Printable(Text(operation, "on_row_delete") ?? "keep")})");
        }

        return string.Join(", ", parts);
    }

    private static string AlterWords(JsonElement operation)
    {
        var parts = new List<string>();
        if (Flag(operation, "required") is { } required)
        {
            parts.Add(required ? "required" : "optional");
        }

        if (Flag(operation, "drop_default") == true)
        {
            parts.Add("no default");
        }

        if (Value(operation, "default") is { } value)
        {
            parts.Add($"default {value}");
        }

        if (List(operation, "values") is { } values)
        {
            parts.Add($"one of {string.Join(", ", values)}");
        }

        if (OnDelete(operation) is { } onDelete)
        {
            parts.Add($"on delete: {onDelete}");
        }

        if (Text(operation, "bucket") is { } bucket)
        {
            parts.Add($"bucket {Printable(bucket)}");
        }

        if (Text(operation, "on_row_delete") is { } onRowDelete)
        {
            parts.Add($"on row delete: {Printable(onRowDelete)}");
        }

        return string.Join(", ", parts);
    }

    private static string? OnDelete(JsonElement operation) => Text(operation, "on_delete") is { } value ? Printable(value.Replace('_', ' ')) : null;

    private static string RuleWords(IReadOnlyList<string>? principals) => principals switch
    {
        null => "unchanged",
        { Count: 0 } => "nobody",
        _ => string.Join(", ", principals.Select(p => p switch
        {
            "any" => "anyone",
            "guests" => "signed out visitors",
            "users" => "signed in users",
            "owner" => "the row's owner",
            _ when p.StartsWith("label:", StringComparison.Ordinal) => $"users with the label {Printable(p["label:".Length..])}",
            _ when p.StartsWith("user:", StringComparison.Ordinal) => $"the user {Printable(p["user:".Length..])}",
            _ => Printable(p),
        })),
    };

    // An action's list; null when it is left out or null, which keeps what the table has.
    private static List<string>? Rule(JsonElement operation, string action) =>
        operation.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Object ? Strings(rules, action) : null;

    private static List<string>? List(JsonElement operation, string property) => Strings(operation, property)?.ConvertAll(Printable);

    private static List<string>? Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText())]
            : null;

    private static string Name(JsonElement operation, string property) => Text(operation, property) is { } text ? Printable(text) : "?";

    // A default: a string as it is, in quotes so an empty one shows, and any other value as its JSON.
    private static string? Value(JsonElement operation, string property) =>
        !operation.TryGetProperty(property, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null
            : value.ValueKind == JsonValueKind.String ? $"\"{Printable(value.GetString()!)}\""
            : Printable(value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? JsonNode.Parse(value.GetRawText())!.ToJsonString(Output.Relaxed) : value.GetRawText());

    private static bool? Flag(JsonElement operation, string property) =>
        operation.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static string? Text(JsonElement operation, string property) =>
        operation.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
