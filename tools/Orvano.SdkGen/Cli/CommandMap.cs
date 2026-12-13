using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.SdkGen.Contract;
using YamlDotNet.Core;

namespace Orvano.SdkGen.Cli;

/// <summary>One group of the map: where its operations live in the CLI (spec 0070, AC-1).</summary>
/// <param name="Group">The <c>x-orvano-sdk</c> group.</param>
/// <param name="Pointer">The entry's JSON pointer in the map.</param>
/// <param name="Command">The group command's path (space separated words), or null when every operation has an entry.</param>
/// <param name="Description">The group command's help line.</param>
internal sealed record GroupEntry(string Group, string? Command, string? Description, string Pointer);

/// <summary>One operation entry of the map (spec 0070, AC-1).</summary>
internal sealed record OperationEntry
{
    public required string Operation { get; init; }
    public required string Pointer { get; init; }

    /// <summary>A full command path replacing <c>&lt;group command&gt; &lt;method&gt;</c>.</summary>
    public string? Command { get; init; }

    /// <summary>The hand written command that calls it.</summary>
    public string? Handwritten { get; init; }

    /// <summary>Why the CLI has no command for it.</summary>
    public string? None { get; init; }

    /// <summary>Ask before running (AC-11); null means the default (a <c>DELETE</c> asks).</summary>
    public bool? Confirm { get; init; }

    /// <summary>The operation an agent token calls instead (AC-12).</summary>
    public string? AgentOperation { get; init; }

    /// <summary>The text table's columns (AC-13).</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Flag renames: field name to flag name without the leading dashes (AC-4).</summary>
    public IReadOnlyDictionary<string, string> Flags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// <c>cli/commands.yaml</c>: every management operation's home in the CLI, plus the help line of each command path
/// that no group or hand written command owns (spec 0070, AC-1).
/// </summary>
internal sealed record CommandMap(
    IReadOnlyDictionary<string, GroupEntry> Groups,
    IReadOnlyDictionary<string, OperationEntry> Operations,
    IReadOnlyDictionary<string, string> Paths,
    string File)
{
    public const string FileName = "commands.yaml";

    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal) { "version", "paths", "groups", "operations" };
    private static readonly HashSet<string> GroupKeys = new(StringComparer.Ordinal) { "command", "description" };
    private static readonly HashSet<string> OperationKeys = new(StringComparer.Ordinal)
    {
        "command", "handwritten", "none", "confirm", "agent_operation", "columns", "flags",
    };

    /// <summary>Reads the map text, collecting every problem with its pointer.</summary>
    public static (CommandMap? Map, IReadOnlyList<ContractProblem> Problems) Read(string text, string file)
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
            Problem("", "The command map must be a mapping.");
            return (null, problems);
        }

        foreach (var key in root.Select(p => p.Key).Where(k => !RootKeys.Contains(k)))
        {
            Problem("/" + key, $"Unknown key {key}. Allowed: version, paths, groups, operations.");
        }

        if (root["version"] is not JsonValue v || !v.TryGetValue<long>(out var version) || version != 1)
        {
            Problem("/version", "version must be 1.");
        }

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root["paths"] is JsonObject pathNodes)
        {
            foreach (var (path, node) in pathNodes)
            {
                var pointer = "/paths/" + Escape(path);
                if (!IsCommandPath(path))
                {
                    Problem(pointer, $"{path} is not a command path (lowercase words of letters, digits and -, one space apart).");
                }
                else if (Text(node) is { } description)
                {
                    paths[path] = description;
                }
                else
                {
                    Problem(pointer, "A path's description must be a non empty string.");
                }
            }
        }
        else if (root["paths"] is not null)
        {
            Problem("/paths", "paths must be a mapping of command path to help line.");
        }

        var groups = new Dictionary<string, GroupEntry>(StringComparer.Ordinal);
        if (root["groups"] is JsonObject groupNodes)
        {
            foreach (var (group, node) in groupNodes)
            {
                var pointer = "/groups/" + Escape(group);
                if (node is not JsonObject entry)
                {
                    Problem(pointer, "A group entry must be a mapping.");
                    continue;
                }

                foreach (var key in entry.Select(p => p.Key).Where(k => !GroupKeys.Contains(k)))
                {
                    Problem(pointer + "/" + key, $"Unknown key {key}. Allowed: command, description.");
                }

                var command = OptionalText(entry, "command", pointer, Problem);
                var description = OptionalText(entry, "description", pointer, Problem);
                if (command is not null && !IsCommandPath(command))
                {
                    Problem(pointer + "/command", $"{command} is not a command path.");
                }

                if (command is not null && description is null)
                {
                    Problem(pointer + "/description", "A group with a command needs a description.");
                }

                groups[group] = new GroupEntry(group, command, description, pointer);
            }
        }
        else if (root["groups"] is not null)
        {
            Problem("/groups", "groups must be a mapping.");
        }

        var operations = new Dictionary<string, OperationEntry>(StringComparer.Ordinal);
        if (root["operations"] is JsonObject operationNodes)
        {
            foreach (var (id, node) in operationNodes)
            {
                var pointer = "/operations/" + Escape(id);
                if (node is not JsonObject entry)
                {
                    Problem(pointer, "An operation entry must be a mapping.");
                    continue;
                }

                foreach (var key in entry.Select(p => p.Key).Where(k => !OperationKeys.Contains(k)))
                {
                    Problem(pointer + "/" + key, $"Unknown key {key}. Allowed: {string.Join(", ", OperationKeys.Order(StringComparer.Ordinal))}.");
                }

                var command = OptionalText(entry, "command", pointer, Problem);
                var handwritten = OptionalText(entry, "handwritten", pointer, Problem);
                var none = OptionalText(entry, "none", pointer, Problem);
                if (new[] { command, handwritten, none }.Count(x => x is not null) > 1)
                {
                    Problem(pointer, "An entry takes at most one of command, handwritten and none.");
                }

                foreach (var (key, path) in new[] { ("command", command), ("handwritten", handwritten) })
                {
                    if (path is not null && !IsCommandPath(path))
                    {
                        Problem(pointer + "/" + key, $"{path} is not a command path.");
                    }
                }

                bool? confirm = null;
                if (entry["confirm"] is { } confirmNode)
                {
                    if (confirmNode is JsonValue cv && cv.TryGetValue<bool>(out var c))
                    {
                        confirm = c;
                    }
                    else
                    {
                        Problem(pointer + "/confirm", "confirm must be true or false.");
                    }
                }

                List<string>? columns = null;
                if (entry["columns"] is { } columnNode)
                {
                    if (columnNode is JsonArray list && list.Count > 0 && list.All(n => Text(n) is not null))
                    {
                        columns = [.. list.Select(n => Text(n)!)];
                    }
                    else
                    {
                        Problem(pointer + "/columns", "columns must be a non empty list of field names.");
                    }
                }

                var flags = new Dictionary<string, string>(StringComparer.Ordinal);
                if (entry["flags"] is { } flagNode)
                {
                    if (flagNode is JsonObject flagMap)
                    {
                        foreach (var (field, flag) in flagMap)
                        {
                            if (Text(flag) is { } name && IsFlagName(name))
                            {
                                flags[field] = name;
                            }
                            else
                            {
                                Problem(pointer + "/flags/" + Escape(field), "A flag name is lowercase letters, digits and -, with no leading dashes.");
                            }
                        }
                    }
                    else
                    {
                        Problem(pointer + "/flags", "flags must be a mapping of field name to flag name.");
                    }
                }

                operations[id] = new OperationEntry
                {
                    Operation = id,
                    Pointer = pointer,
                    Command = command,
                    Handwritten = handwritten,
                    None = none,
                    Confirm = confirm,
                    AgentOperation = OptionalText(entry, "agent_operation", pointer, Problem),
                    Columns = columns,
                    Flags = flags,
                };
            }
        }
        else if (root["operations"] is not null)
        {
            Problem("/operations", "operations must be a mapping.");
        }

        return problems.Count > 0 ? (null, problems) : (new CommandMap(groups, operations, paths, file), problems);
    }

    /// <summary>Lowercase words of letters, digits and <c>-</c>, one space apart.</summary>
    public static bool IsCommandPath(string path) =>
        path.Length > 0 && path.Split(' ').All(IsFlagName);

    /// <summary>A flag or command word: starts with a letter, then lowercase letters, digits and single <c>-</c>.</summary>
    public static bool IsFlagName(string name) =>
        name.Length > 0 && name[0] is >= 'a' and <= 'z' && !name.EndsWith('-') && !name.Contains("--", StringComparison.Ordinal)
        && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && ((string)value!).Trim() is { Length: > 0 } text ? text : null;

    private static string? OptionalText(JsonObject entry, string key, string pointer, Action<string, string> problem)
    {
        if (entry[key] is not { } node)
        {
            return null;
        }

        if (Text(node) is { } text)
        {
            return text;
        }

        problem(pointer + "/" + key, $"{key} must be a non empty string.");
        return null;
    }

    private static string Escape(string token) => token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
