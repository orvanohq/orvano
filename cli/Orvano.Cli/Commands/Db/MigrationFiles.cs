using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>One migration file: <c>orvano/migrations/&lt;yyyyMMddHHmmss&gt;_&lt;name&gt;.json</c>.</summary>
/// <param name="File">The file name, such as <c>20261208120000_add_posts.json</c>.</param>
/// <param name="Stem">The name without <c>.json</c>: the migration's <c>description</c> on the server.</param>
/// <param name="Operations">The operations, exactly as spec 0028's plan request takes them.</param>
internal sealed record MigrationFile(string File, string Stem, IReadOnlyList<JsonElement> Operations);

/// <summary>A migration file and whether the project already applied it (spec 0031, AC-16).</summary>
internal sealed record FileState(MigrationFile File, MigrationBody? Applied, bool OutOfOrder);

/// <summary>Reads and checks the migration files, and works out what is applied (spec 0031, AC-15 to AC-17).</summary>
internal static partial class MigrationFiles
{
    /// <summary>At most this many operations in one file, as one plan takes (spec 0028).</summary>
    public const int MaxOperations = 500;

    [GeneratedRegex("^[a-z0-9][a-z0-9_]{0,62}$")]
    public static partial Regex NameShape();

    [GeneratedRegex(@"^[0-9]{14}_[a-z0-9][a-z0-9_]{0,62}\.json$")]
    private static partial Regex FileShape();

    /// <summary>Every <c>.json</c> file in the folder, checked, sorted by name. Other files are ignored.</summary>
    public static IReadOnlyList<MigrationFile> Read(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var files = new List<MigrationFile>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (!FileShape().IsMatch(name))
            {
                throw CliErrors.MigrationFileInvalid(name, "the name must be <yyyyMMddHHmmss>_<name>.json, with a lowercase name of letters, digits and underscores.");
            }

            files.Add(new MigrationFile(name, name[..^".json".Length], Parse(name, File.ReadAllBytes(path))));
        }

        return files;
    }

    /// <summary>Checks one file's body: an object holding exactly an <c>operations</c> array of at most 500 objects.</summary>
    public static IReadOnlyList<JsonElement> Parse(string name, ReadOnlySpan<byte> utf8)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException e)
        {
            throw CliErrors.MigrationFileInvalid(name, $"it is not valid JSON ({e.Message}).");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CliErrors.MigrationFileInvalid(name, "the file must hold one object: {\"operations\": [ ... ]}.");
            }

            var properties = root.EnumerateObject().Select(p => p.Name).ToList();
            if (properties is not ["operations"] || root.GetProperty("operations") is not { ValueKind: JsonValueKind.Array } operations)
            {
                throw CliErrors.MigrationFileInvalid(name, "the object must hold exactly one field, operations, an array.");
            }

            if (operations.GetArrayLength() > MaxOperations)
            {
                throw CliErrors.MigrationFileInvalid(name, $"it holds {operations.GetArrayLength()} operations; one file takes at most {MaxOperations}. Split it into more files.");
            }

            var list = new List<JsonElement>();
            var index = 0;
            foreach (var operation in operations.EnumerateArray())
            {
                if (operation.ValueKind != JsonValueKind.Object)
                {
                    throw CliErrors.MigrationFileInvalid(name, $"operation {index} is not an object.");
                }

                list.Add(operation.Clone());
                index++;
            }

            return list;
        }
    }

    /// <summary>
    /// Matches files to applied migrations by <c>description</c> (the earliest applied one wins), flags a pending file
    /// that sorts before the newest applied file as out of order, and returns the applied migrations no file matched.
    /// </summary>
    public static (IReadOnlyList<FileState> Files, IReadOnlyList<MigrationBody> RemoteOnly) Match(IReadOnlyList<MigrationFile> files, IReadOnlyList<MigrationBody> applied)
    {
        var byStem = new Dictionary<string, MigrationBody>(StringComparer.Ordinal);
        var stems = files.Select(f => f.Stem).ToHashSet(StringComparer.Ordinal);
        var remoteOnly = new List<MigrationBody>();
        foreach (var migration in applied.OrderBy(m => m.AppliedAt ?? m.CreatedAt).ThenBy(m => m.Version ?? long.MaxValue))
        {
            if (migration.Description is { } description && stems.Contains(description) && byStem.TryAdd(description, migration))
            {
                continue;
            }

            remoteOnly.Add(migration);
        }

        var newestApplied = files.Where(f => byStem.ContainsKey(f.Stem)).Select(f => f.File).Max(StringComparer.Ordinal);
        var states = files
            .Select(f => byStem.TryGetValue(f.Stem, out var match)
                ? new FileState(f, match, false)
                : new FileState(f, null, newestApplied is not null && string.CompareOrdinal(f.File, newestApplied) < 0))
            .ToList();
        return (states, remoteOnly);
    }

    /// <summary>
    /// The names one file's own plan will put in <c>confirm</c>, by spec 0028's rule: a drop of a table that existed
    /// before the file (<c>table</c>), or of a column of one (<c>table.column</c>) unless the same file then drops that
    /// table. Renames carry a table's identity forward. Sorted, no duplicates.
    /// </summary>
    public static IReadOnlyList<string> LocalConfirm(IReadOnlyList<JsonElement> operations)
    {
        var tables = new Dictionary<string, (int Key, bool IsNew)>(StringComparer.Ordinal);
        var nextKey = 0;
        var dropped = new HashSet<int>();
        var confirm = new List<(int Key, string Name, bool IsTable)>();

        (int Key, bool IsNew) Find(string name)
        {
            if (!tables.TryGetValue(name, out var table))
            {
                table = (nextKey++, false);
                tables[name] = table;
            }

            return table;
        }

        foreach (var operation in operations)
        {
            var type = Text(operation, "type");
            var name = Text(operation, "table");
            if (type is null || name is null)
            {
                continue;
            }

            switch (type)
            {
                case "create_table":
                    tables[name] = (nextKey++, true);
                    break;
                case "rename_table" when Text(operation, "new_name") is { } newName:
                    var renamed = Find(name);
                    tables.Remove(name);
                    tables[newName] = renamed;
                    break;
                case "drop_table":
                    var table = Find(name);
                    tables.Remove(name);
                    dropped.Add(table.Key);
                    if (!table.IsNew)
                    {
                        confirm.Add((table.Key, name, true));
                    }

                    break;
                case "drop_column" when Text(operation, "column") is { } column:
                    var owner = Find(name);
                    if (!owner.IsNew)
                    {
                        confirm.Add((owner.Key, $"{name}.{column}", false));
                    }

                    break;
            }
        }

        return confirm
            .Where(c => c.IsTable || !dropped.Contains(c.Key))
            .Select(c => c.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string? Text(JsonElement operation, string property) =>
        operation.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
