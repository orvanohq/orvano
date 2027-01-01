using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>One migration file: <c>orvano/migrations/&lt;yyyyMMddHHmmss&gt;_&lt;name&gt;.json</c>.</summary>
/// <param name="File">The file name, such as <c>20261208120000_add_posts.json</c>.</param>
/// <param name="Stem">The name without <c>.json</c>.</param>
/// <param name="Operations">The operations, exactly as spec 0028's plan request takes them.</param>
/// <param name="DescriptionSet">Whether the file holds a <c>description</c> field (spec 0075, AC-23).</param>
/// <param name="FileDescription">That field's value, <see langword="null"/> included.</param>
/// <param name="Sha256">The SHA-256 of the bytes the operations were read from, for a plan (spec 0075, AC-12).</param>
internal sealed record MigrationFile(string File, string Stem, IReadOnlyList<JsonElement> Operations, bool DescriptionSet = false, string? FileDescription = null,
    string Sha256 = "")
{
    /// <summary>The migration's <c>description</c> on the server: the file's own field when present, else the stem.</summary>
    public string? Description => DescriptionSet ? FileDescription : Stem;
}

/// <summary>A migration file and whether the project already applied it (spec 0031, AC-16).</summary>
internal sealed record FileState(MigrationFile File, MigrationBody? Applied, bool OutOfOrder);

/// <summary>Reads and checks the migration files, and works out what is applied (spec 0031, AC-15 to AC-17).</summary>
internal static partial class MigrationFiles
{
    /// <summary>At most this many operations in one file, as one plan takes (spec 0028).</summary>
    public const int MaxOperations = 500;

    /// <summary>A description is 1 to 200 characters, as the server keeps it (spec 0028).</summary>
    public const int MaxDescriptionLength = 200;

    [GeneratedRegex("^[a-z0-9][a-z0-9_]{0,62}\\z")]
    public static partial Regex NameShape();

    [GeneratedRegex(@"^[0-9]{14}_[a-z0-9][a-z0-9_]{0,62}\.json\z")]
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

            var bytes = File.ReadAllBytes(path);
            var (operations, set, description) = ParseWithDescription(name, bytes);
            files.Add(new MigrationFile(name, name[..^".json".Length], operations, set, description, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        return files;
    }

    /// <summary>Checks one file's body: an object holding an <c>operations</c> array of at most 500 objects, and optionally <c>description</c>.</summary>
    public static IReadOnlyList<JsonElement> Parse(string name, ReadOnlySpan<byte> utf8) => ParseWithDescription(name, utf8).Operations;

    /// <summary>
    /// Checks one file's body and answers its operations and its <c>description</c> field (spec 0075, AC-23): a string of
    /// 1 to 200 characters or <see langword="null"/>, when present.
    /// </summary>
    public static (IReadOnlyList<JsonElement> Operations, bool DescriptionSet, string? Description) ParseWithDescription(string name, ReadOnlySpan<byte> utf8)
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
            if (!properties.Contains("operations") || properties.Any(p => p is not ("operations" or "description")) || properties.Count != properties.Distinct().Count()
                || root.GetProperty("operations") is not { ValueKind: JsonValueKind.Array } operations)
            {
                throw CliErrors.MigrationFileInvalid(name, "the object must hold operations, an array, and may hold description.");
            }

            var descriptionSet = root.TryGetProperty("description", out var described);
            string? description = null;
            if (descriptionSet)
            {
                if (described.ValueKind == JsonValueKind.String && described.GetString() is { Length: > 0 and <= MaxDescriptionLength } text)
                {
                    description = text;
                }
                else if (described.ValueKind != JsonValueKind.Null)
                {
                    throw CliErrors.MigrationFileInvalid(name, $"description must be a string of 1 to {MaxDescriptionLength} characters, or null.");
                }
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

            return (list, descriptionSet, description);
        }
    }

    /// <summary>
    /// Pairs files and applied migrations (spec 0075, AC-23): the k-th file of a description (in name order) with the k-th
    /// applied migration of that description (in applied order); a file whose <c>description</c> is <see langword="null"/>
    /// with an applied migration whose description is <see langword="null"/> and whose operations equal the file's
    /// (<see cref="SameOperations"/>). A pending file that sorts before the newest applied file is out of order;
    /// the applied migrations no file pairs with are answered in applied order.
    /// </summary>
    public static (IReadOnlyList<FileState> Files, IReadOnlyList<MigrationBody> RemoteOnly) Match(IReadOnlyList<MigrationFile> files, IReadOnlyList<MigrationBody> applied)
    {
        var ordered = applied.OrderBy(m => m.AppliedAt ?? m.CreatedAt).ThenBy(m => m.Version ?? long.MaxValue).ToList();
        var used = new HashSet<MigrationBody>(ReferenceEqualityComparer.Instance);
        var matches = new Dictionary<MigrationFile, MigrationBody>(ReferenceEqualityComparer.Instance);
        foreach (var file in files)
        {
            var match = file.Description is { } description
                ? ordered.FirstOrDefault(m => !used.Contains(m) && m.Description == description)
                : ordered.FirstOrDefault(m => !used.Contains(m) && m.Description is null && m.Operations is { } ops && SameOperations(ops, file.Operations));
            if (match is not null)
            {
                used.Add(match);
                matches[file] = match;
            }
        }

        var newestApplied = files.Where(matches.ContainsKey).Select(f => f.File).Max(StringComparer.Ordinal);
        var states = files
            .Select(f => matches.TryGetValue(f, out var match)
                ? new FileState(f, match, false)
                : new FileState(f, null, newestApplied is not null && string.CompareOrdinal(f.File, newestApplied) < 0))
            .ToList();
        return (states, [.. ordered.Where(m => !used.Contains(m))]);
    }

    /// <summary>Whether two operation lists are equal by <see cref="WithoutNulls"/>.</summary>
    public static bool SameOperations(IReadOnlyList<JsonElement> a, IReadOnlyList<JsonElement> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => JsonNode.DeepEquals(WithoutNulls(pair.First), WithoutNulls(pair.Second)));

    /// <summary>
    /// An operation as a tree with every <see langword="null"/> member removed, at any depth but inside a <c>default</c>,
    /// whose own nulls are part of the value (spec 0075, AC-24).
    /// </summary>
    public static JsonNode? WithoutNulls(JsonElement element) => Strip(JsonNode.Parse(element.GetRawText()));

    private static JsonNode? Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Where(p => p.Value is null).Select(p => p.Key).ToList())
                {
                    obj.Remove(key);
                }

                foreach (var (key, child) in obj)
                {
                    if (key == "default")
                    {
                        continue;
                    }

                    Strip(child);
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    Strip(child);
                }

                break;
        }

        return node;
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
