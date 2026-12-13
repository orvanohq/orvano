using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;

namespace Orvano.SdkGen.Cli;

/// <summary>
/// Places every management operation in the CLI through the command map and judges whether the runtime can drive it
/// (spec 0070, AC-1, AC-2, AC-4). Every problem names the map key or the contract pointer it comes from.
/// </summary>
internal sealed class CliModelBuilder
{
    /// <summary>Flags the root or the runtime owns (AC-4). A field that would take one must be renamed in the map.</summary>
    public static readonly IReadOnlySet<string> ReservedFlags = new HashSet<string>(StringComparer.Ordinal)
    {
        "json", "dry-run", "no-input", "url", "project", "help", "version", "data", "all", "yes", "reason",
    };

    /// <summary>Paging flags, reserved on a cursor list only.</summary>
    public static readonly IReadOnlySet<string> PagingFlags = new HashSet<string>(StringComparer.Ordinal) { "limit", "cursor" };

    /// <summary>The most default columns a table shows (AC-13).</summary>
    public const int MaxDefaultColumns = 6;

    private readonly IReadOnlyList<OperationRecord> _operations;
    private readonly IReadOnlyDictionary<string, SchemaRecord> _schemas;
    private readonly CommandMap _map;
    private readonly string _openApi;
    private readonly List<ContractProblem> _problems = [];

    private CliModelBuilder(IReadOnlyList<OperationRecord> operations, IReadOnlyDictionary<string, SchemaRecord> schemas, CommandMap map, string openApi)
    {
        _operations = operations;
        _schemas = schemas;
        _map = map;
        _openApi = openApi;
    }

    /// <summary>Builds the CLI model from the management operations (contract order) and the map.</summary>
    public static (CliModel? Model, IReadOnlyList<ContractProblem> Problems) Build(
        IReadOnlyList<OperationRecord> managementOperations, IReadOnlyDictionary<string, SchemaRecord> schemas, CommandMap map, string openApiFile)
    {
        var builder = new CliModelBuilder(managementOperations, schemas, map, openApiFile);
        var model = builder.BuildModel();
        return builder._problems.Count > 0 ? (null, builder._problems) : (model, []);
    }

    private CliModel BuildModel()
    {
        var byId = _operations.ToDictionary(o => o.Id, StringComparer.Ordinal);
        var groups = _operations.Select(o => o.Group).ToHashSet(StringComparer.Ordinal);

        foreach (var group in _map.Groups.Values.Where(g => !groups.Contains(g.Group)))
        {
            MapProblem(group.Pointer, $"The contract has no management group {group.Group}.");
        }

        foreach (var entry in _map.Operations.Values.Where(e => !byId.ContainsKey(e.Operation)))
        {
            MapProblem(entry.Pointer, $"The contract has no management operation {entry.Operation}.");
        }

        var commands = new List<CliCommand>();
        var elsewhere = new List<CliElsewhere>();
        var handwritten = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var operation in _operations)
        {
            _map.Operations.TryGetValue(operation.Id, out var entry);
            _map.Groups.TryGetValue(operation.Group, out var group);
            if (entry?.Handwritten is { } path)
            {
                handwritten.Add(path);
                CheckNoOverrides(entry);
                elsewhere.Add(new CliElsewhere(operation, path, null));
                continue;
            }

            if (entry?.None is { } reason)
            {
                CheckNoOverrides(entry);
                elsewhere.Add(new CliElsewhere(operation, null, reason));
                continue;
            }

            if (entry?.Command is null && group?.Command is null)
            {
                Problem(operation.Pointer, $"{operation.Id} has no home in the CLI. Give its group a command in {_map.File}, or give it an entry (command, handwritten or none).");
                continue;
            }

            if (Command(operation, entry, group, byId) is { } command)
            {
                commands.Add(command);
            }
        }

        CheckPaths(commands, handwritten);
        var groupList = Groups(commands, handwritten);
        return new CliModel(commands, [.. handwritten], groupList, elsewhere);
    }

    private void CheckNoOverrides(OperationEntry entry)
    {
        if (entry.Confirm is not null || entry.AgentOperation is not null || entry.Columns is not null || entry.Flags.Count > 0)
        {
            MapProblem(entry.Pointer, "A handwritten or none entry takes no confirm, agent_operation, columns or flags.");
        }
    }

    private CliCommand? Command(OperationRecord operation, OperationEntry? entry, GroupEntry? group, Dictionary<string, OperationRecord> byId)
    {
        var where = entry?.Pointer ?? group?.Pointer ?? "";
        var before = _problems.Count;
        if (operation.BodySchema is not null && operation.BodyKind != BodyKind.Json)
        {
            Problem(operation.Pointer + "/requestBody", $"{operation.Id} takes a {operation.BodyKind} body, which the CLI runtime cannot send. Mark it handwritten or none in {_map.File}.");
        }

        if (operation.Response.Kind == ResponseKind.Binary)
        {
            Problem(operation.Pointer + "/responses", $"{operation.Id} answers bytes, which the CLI runtime cannot print. Mark it handwritten or none in {_map.File}.");
        }

        var path = entry?.Command is { } full ? full.Split(' ') : [.. group!.Command!.Split(' '), Naming.Kebab(operation.Method)];
        var renames = entry?.Flags ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var arguments = new List<CliArgument>();
        foreach (var parameter in operation.PathParameters)
        {
            var integer = parameter.Type is ScalarType { Kind: ScalarKind.Integer };
            if (!integer && StringValues(parameter.Type) is null)
            {
                Problem(parameter.Pointer, $"The path parameter {parameter.Name} of {operation.Id} is not a string or an integer, which the CLI takes as an argument.");
            }

            arguments.Add(new CliArgument(parameter.Name, integer, parameter.Description));
        }

        var query = new List<CliField>();
        foreach (var parameter in operation.OtherParameters.Where(p => p.Location == ParameterLocation.Query))
        {
            if (operation.Cursor && parameter.Name is "cursor" or "limit")
            {
                continue;
            }

            var kind = QueryKind(parameter.Type, out var values);
            if (kind is null)
            {
                Problem(parameter.Pointer, $"The query parameter {parameter.Name} of {operation.Id} is not a string, integer or boolean.");
                continue;
            }

            var queryFlag = FlagFor(operation, parameter.Name, renames, used, where);
            if (kind == CliFieldKind.Boolean)
            {
                NegatedFlag(operation, queryFlag, used, where);
            }

            query.Add(new CliField(parameter.Name, queryFlag, kind.Value, values, parameter.Required, parameter.Description));
        }

        if (operation.OtherParameters.Any(p => p.Location == ParameterLocation.Header))
        {
            Problem(operation.Pointer + "/parameters", $"{operation.Id} takes a header parameter, which the CLI runtime cannot send. Mark it handwritten or none in {_map.File}.");
        }

        List<CliField>? body = null;
        if (operation.BodySchema is { } bodySchema && operation.BodyKind == BodyKind.Json)
        {
            body = [];
            if (_schemas.TryGetValue(bodySchema, out var schema) && schema is ObjectSchema objectSchema)
            {
                foreach (var property in objectSchema.Properties)
                {
                    var kind = FieldKind(property, out var values);
                    var flag = FlagFor(operation, property.WireName, renames, used, where);
                    if (kind == CliFieldKind.Secret && !used.Add(flag + "-file"))
                    {
                        MapProblem(where, $"The flag --{flag}-file of {operation.Id} appears twice.");
                    }

                    if (kind == CliFieldKind.Boolean)
                    {
                        NegatedFlag(operation, flag, used, where);
                    }

                    body.Add(new CliField(property.WireName, flag, kind, values, property.Required, property.Description));
                }
            }
        }

        foreach (var field in renames.Keys.Where(f => !query.Any(q => q.Name == f) && !(body?.Any(b => b.Name == f) ?? false)))
        {
            MapProblem(entry!.Pointer + "/flags", $"{operation.Id} has no query parameter or body property {field}.");
        }

        CliAgentVariant? agent = null;
        if (entry?.AgentOperation is { } agentId)
        {
            if (!byId.TryGetValue(agentId, out var variant))
            {
                MapProblem(entry.Pointer + "/agent_operation", $"The contract has no management operation {agentId}.");
            }
            else if (!variant.PathParameters.Select(p => p.Name).SequenceEqual(operation.PathParameters.Select(p => p.Name), StringComparer.Ordinal))
            {
                MapProblem(entry.Pointer + "/agent_operation", $"{agentId} must take the same path parameters as {operation.Id}.");
            }
            else
            {
                agent = new CliAgentVariant(variant.Id, variant.HttpMethod, variant.Path);
            }
        }

        var (tableProperty, defaultColumns, columnSource) = Table(operation);
        IReadOnlyList<string> columns = defaultColumns;
        if (entry?.Columns is { } mapped)
        {
            if (columnSource is null)
            {
                MapProblem(entry.Pointer + "/columns", $"{operation.Id} answers no table, so it takes no columns.");
            }
            else
            {
                foreach (var column in mapped.Where(c => !columnSource.Properties.Any(p => p.WireName == c)))
                {
                    MapProblem(entry.Pointer + "/columns", $"{columnSource.Name} has no property {column}.");
                }
            }

            columns = mapped;
        }

        if (_problems.Count > before)
        {
            return null;
        }

        return new CliCommand
        {
            Operation = operation,
            Path = path,
            Arguments = arguments,
            Query = query,
            Body = body,
            Confirm = entry?.Confirm ?? operation.HttpMethod == "DELETE",
            Agent = agent,
            TableProperty = tableProperty,
            Columns = columns,
        };
    }

    private string FlagFor(OperationRecord operation, string name, IReadOnlyDictionary<string, string> renames, HashSet<string> used, string where)
    {
        var flag = renames.TryGetValue(name, out var renamed) ? renamed : Naming.Kebab(name);
        if (ReservedFlags.Contains(flag) || (operation.Cursor && PagingFlags.Contains(flag)))
        {
            MapProblem(where, $"The flag --{flag} of {operation.Id} collides with a flag the CLI owns. Rename it under flags in {_map.File}.");
        }
        else if (!used.Add(flag))
        {
            MapProblem(where, $"The flag --{flag} of {operation.Id} appears twice. Rename one under flags in {_map.File}.");
        }

        return flag;
    }

    /// <summary>A boolean takes <c>--name</c> and <c>--no-name</c> (AC-5), so the second form must be free too.</summary>
    private void NegatedFlag(OperationRecord operation, string flag, HashSet<string> used, string where)
    {
        var negated = "no-" + flag;
        if (ReservedFlags.Contains(negated) || !used.Add(negated))
        {
            MapProblem(where, $"The flag --{negated} of {operation.Id} collides with another flag. Rename {flag} under flags in {_map.File}.");
        }
    }

    /// <summary>The kind of a query parameter: strings (typed IDs, enums and times included), integers and booleans.</summary>
    private CliFieldKind? QueryKind(TypeRef type, out IReadOnlyList<string> values)
    {
        values = [];
        var inner = type is NullableType nullable ? nullable.Inner : type;
        switch (inner)
        {
            case ScalarType { Kind: ScalarKind.Integer }:
                return CliFieldKind.Integer;
            case ScalarType { Kind: ScalarKind.Boolean }:
                return CliFieldKind.Boolean;
            default:
                if (StringValues(inner) is { } enumValues)
                {
                    values = enumValues;
                    return enumValues.Count > 0 ? CliFieldKind.Enum : CliFieldKind.String;
                }

                return null;
        }
    }

    private CliFieldKind FieldKind(PropertyRecord property, out IReadOnlyList<string> values)
    {
        values = [];
        var inner = property.Type is NullableType nullable ? nullable.Inner : property.Type;
        if (property.Secret)
        {
            return CliFieldKind.Secret;
        }

        switch (inner)
        {
            case ScalarType { Kind: ScalarKind.Integer }:
                return CliFieldKind.Integer;
            case ScalarType { Kind: ScalarKind.Boolean }:
                return CliFieldKind.Boolean;
            case ArrayType array when StringValues(array.Item is NullableType n ? n.Inner : array.Item) is { } itemValues:
                values = itemValues;
                return CliFieldKind.StringArray;
            default:
                if (StringValues(inner) is { } enumValues)
                {
                    values = enumValues;
                    return enumValues.Count > 0 ? CliFieldKind.Enum : CliFieldKind.String;
                }

                return CliFieldKind.Json;
        }
    }

    /// <summary>For a string type, its enum values (empty for a plain string); null for anything else.</summary>
    private IReadOnlyList<string>? StringValues(TypeRef type) => type switch
    {
        ScalarType { Kind: ScalarKind.String or ScalarKind.DateTime } => [],
        InlineEnumType inline => inline.Values,
        NamedType named when _schemas.TryGetValue(named.SchemaName, out var schema) => schema switch
        {
            StringSchema => [],
            EnumSchema e => e.Values,
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// The table an answer holds (AC-13): a page's items, or a plain answer's <c>data</c> list of objects; its default
    /// columns are <c>id</c> when present, then the item's required scalar properties in order, at most six.
    /// </summary>
    private (string? Property, IReadOnlyList<string> Columns, ObjectSchema? Item) Table(OperationRecord operation)
    {
        ObjectSchema? item = null;
        if (operation.Response.Kind == ResponseKind.Page && operation.Response.SchemaName is { } pageItem)
        {
            item = _schemas.GetValueOrDefault(pageItem) as ObjectSchema;
        }
        else if (operation.Response.Kind == ResponseKind.Model && operation.Response.SchemaName is { } model
            && _schemas.GetValueOrDefault(model) is ObjectSchema answer
            && answer.Properties.FirstOrDefault(p => p.WireName == "data") is { Type: ArrayType { Item: NamedType listItem } })
        {
            item = _schemas.GetValueOrDefault(listItem.SchemaName) as ObjectSchema;
        }

        if (item is null)
        {
            return (null, [], null);
        }

        var columns = new List<string>();
        if (item.Properties.Any(p => p.WireName == "id"))
        {
            columns.Add("id");
        }

        foreach (var property in item.Properties.Where(p => p.Required && p.WireName != "id" && IsScalar(p.Type)))
        {
            if (columns.Count == MaxDefaultColumns)
            {
                break;
            }

            columns.Add(property.WireName);
        }

        return ("data", columns, item);
    }

    private bool IsScalar(TypeRef type)
    {
        var inner = type is NullableType nullable ? nullable.Inner : type;
        return inner is ScalarType || StringValues(inner) is not null;
    }

    private void CheckPaths(List<CliCommand> commands, SortedSet<string> handwritten)
    {
        var seen = new Dictionary<string, CliCommand>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            var path = command.CommandPath;
            if (seen.TryGetValue(path, out var other))
            {
                Problem(command.Operation.Pointer, $"{command.Operation.Id} and {other.Operation.Id} both become orvano {path}. Give one a command in {_map.File}.");
            }
            else if (handwritten.Contains(path))
            {
                Problem(command.Operation.Pointer, $"{command.Operation.Id} becomes orvano {path}, which a hand written command already is.");
            }
            else
            {
                seen[path] = command;
            }
        }

        foreach (var command in commands)
        {
            if (commands.Any(c => c.CommandPath.StartsWith(command.CommandPath + " ", StringComparison.Ordinal)))
            {
                Problem(command.Operation.Pointer, $"orvano {command.CommandPath} ({command.Operation.Id}) is both a generated command and a group of generated commands.");
            }
        }
    }

    /// <summary>The group commands the generated paths pass through that no hand written command provides, with their help lines.</summary>
    private List<CliGroup> Groups(List<CliCommand> commands, SortedSet<string> handwritten)
    {
        var handwrittenPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in handwritten)
        {
            var words = path.Split(' ');
            for (var i = 1; i <= words.Length; i++)
            {
                handwrittenPrefixes.Add(string.Join(' ', words[..i]));
            }
        }

        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in _map.Groups.Values.Where(g => g.Command is not null))
        {
            descriptions.TryAdd(group.Command!, group.Description!);
        }

        foreach (var (path, description) in _map.Paths)
        {
            if (!descriptions.TryAdd(path, description))
            {
                MapProblem("/paths/" + path, $"{path} already has a description from its group.");
            }
        }

        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            for (var i = 1; i < command.Path.Count; i++)
            {
                var prefix = string.Join(' ', command.Path.Take(i));
                if (handwrittenPrefixes.Contains(prefix))
                {
                    continue;
                }

                if (descriptions.TryGetValue(prefix, out var description))
                {
                    result[prefix] = description;
                }
                else
                {
                    Problem(command.Operation.Pointer, $"orvano {prefix} (on the way to {command.Operation.Id}) has no help line. Add it under paths in {_map.File}.");
                }
            }
        }

        return [.. result.Select(p => new CliGroup(p.Key, p.Value))];
    }

    private void Problem(string pointer, string message) => _problems.Add(new ContractProblem(_openApi, pointer, message));

    private void MapProblem(string pointer, string message) => _problems.Add(new ContractProblem(_map.File, pointer, message));
}
