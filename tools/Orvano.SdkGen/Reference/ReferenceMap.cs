using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.SdkGen.Contract;
using YamlDotNet.Core;

namespace Orvano.SdkGen.Reference;

/// <summary>One page of the API reference: a surface, the operation groups it shows and the words above them.</summary>
/// <param name="Path">The page's path under the reference folder, such as <c>client/rows</c>; its first part is the surface.</param>
/// <param name="Surface">The surface whose operations it shows.</param>
/// <param name="Title">The page's title.</param>
/// <param name="Label">The sidebar's label.</param>
/// <param name="Description">The front matter description.</param>
/// <param name="Intro">Hand written Markdown above the operations, with the links to the guides.</param>
/// <param name="Groups">The <c>x-orvano-sdk</c> groups, in the order they are shown.</param>
/// <param name="Pointer">The entry's JSON pointer in the map.</param>
internal sealed record ReferencePage(
    string Path, Surface Surface, string Title, string Label, string Description, string Intro, IReadOnlyList<string> Groups, string Pointer);

/// <summary>
/// <c>website/api-reference.yaml</c> (spec 0099): which page of the API reference shows each group of operations, and the
/// error codes described once for the whole API instead of on every operation.
/// </summary>
/// <param name="Pages">The pages, in sidebar order.</param>
/// <param name="CommonErrors">The codes said once, on the first page.</param>
/// <param name="Callers">The one kind of caller an operation takes, where the contract cannot say it: <c>user</c>, <c>api_key</c> or <c>agent</c>.</param>
/// <param name="File">The map's file name, for problems.</param>
internal sealed partial record ReferenceMap(
    IReadOnlyList<ReferencePage> Pages, IReadOnlyList<string> CommonErrors, IReadOnlyDictionary<string, string> Callers, string File)
{
    public const string FileName = "api-reference.yaml";

    private static readonly string[] RootKeys = ["version", "common_errors", "callers", "pages"];
    private static readonly string[] PageKeys = ["path", "title", "label", "description", "intro", "groups"];
    private static readonly string[] CallerKinds = ["user", "api_key", "agent"];
    private static readonly string[] LineKeys = ["title", "label", "description"];

    /// <summary>Reads the map text, collecting every problem with its pointer.</summary>
    public static (ReferenceMap? Map, IReadOnlyList<ContractProblem> Problems) Read(string text, string file)
    {
        var problems = new List<ContractProblem>();
        void Problem(string pointer, string message) => problems.Add(new ContractProblem(file, pointer, message));

        JsonObject? root;
        try
        {
            root = YamlToJson.Parse(text) as JsonObject;
        }
        catch (YamlException e)
        {
            Problem("", $"Not valid YAML: {e.Message}");
            return (null, problems);
        }

        if (root is null)
        {
            Problem("", "The reference map must be a mapping.");
            return (null, problems);
        }

        foreach (var key in root.Select(p => p.Key).Where(k => !RootKeys.Contains(k)))
        {
            Problem("/" + key, $"Unknown key {key}. Allowed: {string.Join(", ", RootKeys)}.");
        }

        if (root["version"] is not JsonValue v || !v.TryGetValue<long>(out var version) || version != 1)
        {
            Problem("/version", "version must be 1.");
        }

        var common = Strings(root["common_errors"], "/common_errors", Problem);
        var callers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root["callers"] is JsonObject named)
        {
            foreach (var (operation, node) in named)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var kind) && CallerKinds.Contains(kind))
                {
                    callers[operation] = kind;
                }
                else
                {
                    Problem("/callers/" + operation, $"Must be one of {string.Join(", ", CallerKinds)}.");
                }
            }
        }
        else
        {
            Problem("/callers", "callers must be a mapping of operations.");
        }

        var pages = new List<ReferencePage>();
        if (root["pages"] is JsonArray nodes)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                if (ReadPage(nodes[i], $"/pages/{i}", Problem) is { } page)
                {
                    pages.Add(page);
                }
            }
        }
        else
        {
            Problem("/pages", "pages must be a list.");
        }

        foreach (var twice in pages.GroupBy(p => p.Path, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            Problem(twice.Last().Pointer, $"The page {twice.Key} appears twice.");
        }

        foreach (var twice in pages.GroupBy(p => p.Title, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            Problem(twice.Last().Pointer, $"The title {twice.Key} appears twice.");
        }

        return problems.Count > 0 ? (null, problems) : (new ReferenceMap(pages, common, callers, file), problems);
    }

    private static ReferencePage? ReadPage(JsonNode? node, string pointer, Action<string, string> problem)
    {
        if (node is not JsonObject entry)
        {
            problem(pointer, "A page must be a mapping.");
            return null;
        }

        foreach (var key in entry.Select(p => p.Key).Where(k => !PageKeys.Contains(k)))
        {
            problem(pointer + "/" + key, $"Unknown key {key}. Allowed: {string.Join(", ", PageKeys)}.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in PageKeys.Where(k => k != "groups"))
        {
            if (entry[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim().Length > 0)
            {
                values[key] = text.Trim();
            }
            else
            {
                problem(pointer + "/" + key, $"{key} must be a non empty string.");
            }
        }

        var groups = Strings(entry["groups"], pointer + "/groups", problem);
        if (values.Count < PageKeys.Length - 1 || groups.Count == 0)
        {
            return null;
        }

        // Front matter takes one line and is written in double quotes.
        foreach (var key in LineKeys.Where(k => values[k].Contains('\n', StringComparison.Ordinal) || values[k].Contains('"', StringComparison.Ordinal) || values[k].Contains('\\', StringComparison.Ordinal)))
        {
            problem(pointer + "/" + key, $"{key} must be one line with no double quote and no backslash.");
        }

        var match = PagePath().Match(values["path"]);
        if (!match.Success)
        {
            problem(pointer + "/path", $"{values["path"]} is not a page path: client, server or management, a slash, then lowercase words joined by -.");
            return null;
        }

        var surface = Enum.Parse<Surface>(match.Groups["surface"].Value, ignoreCase: true);
        return new ReferencePage(values["path"], surface, values["title"], values["label"], values["description"], values["intro"], groups, pointer);
    }

    private static List<string> Strings(JsonNode? node, string pointer, Action<string, string> problem)
    {
        var result = new List<string>();
        if (node is not JsonArray { Count: > 0 } items)
        {
            problem(pointer, "Must be a list of at least one name.");
            return result;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 && !result.Contains(text, StringComparer.Ordinal))
            {
                result.Add(text);
            }
            else
            {
                problem($"{pointer}/{i}", "Must be a name that is not in the list yet.");
            }
        }

        return result;
    }

    [GeneratedRegex("^(?<surface>client|server|management)/[a-z0-9]+(-[a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PagePath();
}
