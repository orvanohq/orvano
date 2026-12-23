using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.SdkGen.Cli;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Output;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen.Reference;

/// <summary>
/// The <c>api-docs</c> target (spec 0099): the docs site's API reference, one Markdown page per entry of the reference map
/// plus an index. It reads the whole contract document, so it also shows the operations no SDK method wraps (the realtime
/// socket, the served file link and the tus uploads). Every operation has exactly one page: one with no page, or a map
/// entry with no operation, stops the run. Contract text is escaped, so no summary can add markup or HTML to a page.
/// </summary>
internal sealed partial class MarkdownReferenceTarget
{
    /// <summary>The site path of the reference's index.</summary>
    public const string BaseUrl = "/docs/api/reference/";

    private const string SchemaPrefix = "#/components/schemas/";
    private const string ParameterPrefix = "#/components/parameters/";
    private const string ErrorsUrl = "/docs/api/errors/#";

    // Said once on the index page, or said in the operation's own words, never as a row.
    private static readonly HashSet<string> SharedParameters = new(StringComparer.Ordinal)
    {
        ContractReader.CsrfParameter, ContractReader.ProjectParameter, ContractReader.ProjectOptionalParameter,
        ContractReader.IdempotencyKeyParameter, ContractReader.DryRunParameter, ContractReader.CursorParameter, ContractReader.LimitParameter,
    };

    private static readonly HashSet<string> SharedHeaders = new(StringComparer.Ordinal)
    {
        "Orvano-Request-Id", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset", "Idempotency-Replayed", "Location", "Retry-After",
    };

    private readonly JsonObject _schemas;
    private readonly JsonObject _parameters;
    private readonly string _openApiFile;
    private readonly List<ContractProblem> _problems = [];
    private readonly Dictionary<string, HashSet<string>> _references = new(StringComparer.Ordinal);

    private MarkdownReferenceTarget(JsonObject document, string openApiFile)
    {
        _openApiFile = openApiFile;
        var components = document["components"] as JsonObject;
        _schemas = components?["schemas"] as JsonObject ?? [];
        _parameters = components?["parameters"] as JsonObject ?? [];
    }

    /// <summary>One operation of the contract with the page that shows it.</summary>
    private sealed record Entry(string Id, string Group, Surface Surface, string Method, string Path, JsonObject Node, string Pointer);

    /// <summary>One row of a body or object table.</summary>
    private sealed record FieldView(string Name, string Type, string What);

    /// <summary>Places every operation and renders the pages, or answers every problem found.</summary>
    public static (FileSet Files, IReadOnlyList<ContractProblem> Problems) Render(
        TargetSpec spec, ContractSet contract, ReferenceMap map, bool fixture, string openApiFile)
    {
        var (document, errors) = (contract.Document, contract.Errors);
        var target = new MarkdownReferenceTarget(document, openApiFile);
        var set = new FileSet(spec.OwnedFolder(fixture));
        var entries = Operations(document).ToList();
        target.Place(entries, map);
        target.CheckCommonErrors(entries, errors, map);
        target.CheckCallers(entries, map);
        var pages = new List<object>();
        foreach (var page in map.Pages)
        {
            var own = page.Groups
                .SelectMany(g => entries.Where(e => e.Surface == page.Surface && e.Group == g))
                .ToList();
            set.Add(page.Path + ".md", TemplateRenderer.Render("reference/page", target.PageView(page, own, map)));
            pages.Add(new
            {
                Surface = page.Surface.ToString(),
                page.Label,
                Url = BaseUrl + page.Path + "/",
                page.Description,
                Count = own.Count,
            });
        }

        set.Add("index.md", TemplateRenderer.Render("reference/index", new
        {
            MarkdownHeader = MarkdownCliTarget.Header,
            Total = entries.Count,
            Pages = pages,
            CommonErrors = map.CommonErrors
                .Select(code => errors.FirstOrDefault(e => e.Code == code))
                .Where(e => e is not null)
                .Select(e => new { Code = ErrorLink(e!.Code), e.Status, Title = Text(e.Title) })
                .ToList(),
        }));
        set.Add("events.md", TemplateRenderer.Render("reference/events", new
        {
            MarkdownHeader = MarkdownCliTarget.Header,
            Total = contract.Events.Count,
            Groups = contract.Events
                .GroupBy(e => e.Type.Split('.')[0], StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new { Name = g.Key, Events = g.Select(EventView).ToList() })
                .ToList(),
        }));
        return (set, target._problems);
    }

    private static object EventView(EventRecord item) => new
    {
        item.Type,
        What = string.Join(" ", new[] { Text(item.Description ?? item.Summary), item.Resource is null ? "" : $"Its resource is `{item.Resource}`." }.Where(t => t.Length > 0)),
        Fields = item.Fields.Count == 0 ? "-" : string.Join(", ", item.Fields.Select(f => $"`{f}`")),
    };

    private static IEnumerable<Entry> Operations(JsonObject document)
    {
        if (document["paths"] is not JsonObject paths)
        {
            yield break;
        }

        foreach (var (path, methods) in paths)
        {
            foreach (var (method, node) in methods!.AsObject())
            {
                if (node is JsonObject operation && operation["x-orvano-sdk"] is JsonObject hint)
                {
                    yield return new Entry(
                        operation["operationId"]!.GetValue<string>(),
                        hint["group"]!.GetValue<string>(),
                        Enum.Parse<Surface>(hint["surface"]!.GetValue<string>(), ignoreCase: true),
                        method.ToUpperInvariant(),
                        path,
                        operation,
                        $"/paths/{path.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)}/{method}");
                }
            }
        }
    }

    // Exactly one page per surface and group, and no entry the contract does not have.
    private void Place(List<Entry> entries, ReferenceMap map)
    {
        var places = new Dictionary<(Surface, string), string>();
        foreach (var page in map.Pages)
        {
            for (var i = 0; i < page.Groups.Count; i++)
            {
                var key = (page.Surface, page.Groups[i]);
                var pointer = $"{page.Pointer}/groups/{i}";
                if (!places.TryAdd(key, page.Path))
                {
                    _problems.Add(new ContractProblem(map.File, pointer, $"The {Name(page.Surface)} group {page.Groups[i]} is already on the page {places[key]}."));
                }
                else if (!entries.Any(e => e.Surface == page.Surface && e.Group == page.Groups[i]))
                {
                    _problems.Add(new ContractProblem(map.File, pointer, $"The contract has no {Name(page.Surface)} group {page.Groups[i]}."));
                }
            }
        }

        foreach (var lost in entries.GroupBy(e => (e.Surface, e.Group)).Where(g => !places.ContainsKey(g.Key)))
        {
            _problems.Add(new ContractProblem(_openApiFile, lost.First().Pointer,
                $"The {Name(lost.Key.Surface)} group {lost.Key.Group} has no page in the API reference. Add it to a {Name(lost.Key.Surface)} page in {map.File}."));
        }
    }

    /// <summary>
    /// A client or server operation that needs a credential but no scope takes one kind of caller, which the contract does not
    /// name, so the map must. An entry for an operation that is gone, or for a management one, is a problem too.
    /// </summary>
    private void CheckCallers(List<Entry> entries, ReferenceMap map)
    {
        var open = entries.Where(e => e.Surface != Surface.Management).ToDictionary(Id, StringComparer.Ordinal);
        foreach (var operation in map.Callers.Keys.Where(o => !open.ContainsKey(o)))
        {
            _problems.Add(new ContractProblem(map.File, "/callers/" + operation, $"The contract has no client or server operation {operation}."));
        }

        foreach (var (operation, entry) in open.Where(e => !map.Callers.ContainsKey(e.Key)))
        {
            var needsCredential = entry.Node["security"] is JsonArray security && security.OfType<JsonObject>().Any() && security.OfType<JsonObject>().All(s => s.Count > 0);
            if (needsCredential && entry.Node["x-orvano-scope"]?.GetValue<string>() is null or "none")
            {
                _problems.Add(new ContractProblem(map.File, "/callers", $"{operation} needs a credential and no scope: say who may call it."));
            }
        }

        static string Id(Entry entry) => entry.Node["operationId"]!.GetValue<string>();
    }

    private void CheckCommonErrors(List<Entry> entries, IReadOnlyList<ErrorRecord> errors, ReferenceMap map)
    {
        for (var i = 0; i < map.CommonErrors.Count; i++)
        {
            var code = map.CommonErrors[i];
            if (errors.All(e => e.Code != code))
            {
                _problems.Add(new ContractProblem(map.File, $"/common_errors/{i}", $"The contract has no error code {code}."));
            }
            else if (!entries.Any(e => Codes(e).Contains(code, StringComparer.Ordinal)))
            {
                _problems.Add(new ContractProblem(map.File, $"/common_errors/{i}", $"No operation declares {code}."));
            }
        }
    }

    private object PageView(ReferencePage page, List<Entry> entries, ReferenceMap map)
    {
        var reached = new SortedSet<string>(StringComparer.Ordinal);
        var operations = entries.Select(e => OperationView(e, map, reached)).ToList();

        // Every object and enum the operations reach, and those they reach in turn.
        var queue = new Queue<string>(reached);
        while (queue.TryDequeue(out var name))
        {
            foreach (var next in References(name))
            {
                if (reached.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        var objects = reached.Select(ObjectView).ToList();
        var anchors = entries.Select(e => (Anchor: Anchor(e.Id), From: e.Id)).Concat(reached.Select(n => (Anchor: TypeAnchor(n), From: n))).Append((Anchor: "types", From: "Types"));
        foreach (var twice in anchors.GroupBy(a => a.Anchor, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            _problems.Add(new ContractProblem(map.File, page.Pointer, $"{string.Join(" and ", twice.Select(t => t.From))} share the anchor #{twice.Key} on {page.Path}. Move one group to another page."));
        }

        return new
        {
            MarkdownHeader = MarkdownCliTarget.Header,
            page.Title,
            page.Label,
            page.Description,
            page.Intro,
            Operations = operations,
            Objects = objects,
        };
    }

    private object OperationView(Entry entry, ReferenceMap map, SortedSet<string> reached)
    {
        var node = entry.Node;
        var hint = node["x-orvano-sdk"]!.AsObject();
        var parameters = (node["parameters"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var shared = parameters.Select(ParameterName).Where(n => n is not null).ToHashSet(StringComparer.Ordinal);
        var rows = new List<object>();
        foreach (var parameter in parameters)
        {
            if (ParameterName(parameter) is { } name && SharedParameters.Contains(name))
            {
                continue;
            }

            var resolved = ParameterName(parameter) is { } named ? _parameters[named]!.AsObject() : parameter;
            var schema = resolved["schema"]!.AsObject();
            rows.Add(new
            {
                Name = $"`{resolved["name"]!.GetValue<string>()}`",
                In = resolved["in"]!.GetValue<string>(),
                Type = Type(schema, entry.Pointer, reached),
                What = What(schema, resolved["description"]?.GetValue<string>(), resolved["required"]?.GetValue<bool>() == true),
            });
        }

        var body = Body(entry, reached);
        var takes = new List<string>();
        if (Flag(hint, "idempotency_key"))
        {
            takes.Add($"[`Idempotency-Key`]({BaseUrl}#headers)");
        }

        if (Flag(hint, "dry_run"))
        {
            takes.Add($"[`Orvano-Dry-Run`]({BaseUrl}#headers)");
        }

        if (hint["pagination"]?.GetValue<string>() == "cursor")
        {
            takes.Add("[`cursor` and `limit`](/docs/api/pagination/)");
        }

        var notes = new List<string>();
        if (Flag(node, "x-orvano-websocket"))
        {
            notes.Add("This call upgrades to a WebSocket. The SDKs speak its protocol for you.");
        }

        if (Flag(node, "x-orvano-tus"))
        {
            notes.Add("Part of the tus 1.0.0 resumable upload protocol, which the SDKs speak for you.");
        }

        if (Flag(node, "x-orvano-url"))
        {
            notes.Add("A plain link: a browser opens it with no headers.");
        }

        if (Flag(hint, "secret_response"))
        {
            notes.Add("The answer holds a secret you can see only this once. Store it, and keep it out of logs.");
        }

        if (node["x-mcp"] is JsonObject tool)
        {
            notes.Add($"MCP tool: `{tool["tool"]!.GetValue<string>()}`{(Flag(tool, "destructive") ? " (destructive)" : "")}.");
        }

        var codes = Codes(entry);
        var own = codes.Where(c => !map.CommonErrors.Contains(c, StringComparer.Ordinal)).Select(ErrorLink).ToList();
        var common = codes.Count > own.Count ? $"[common errors]({BaseUrl}#common-errors)" : null;
        return new
        {
            entry.Id,
            Anchor = Anchor(entry.Id),
            Summary = Text(node["summary"]!.GetValue<string>()),
            Description = Text(node["description"]?.GetValue<string>()),
            Request = $"{entry.Method} {entry.Path}",
            Who = Who(entry, shared, map),
            Takes = takes.Count > 0 ? "Takes " + Join(takes, "and") + "." : "",
            Rows = rows,
            Body = body,
            Answers = Answers(entry, reached),
            Notes = string.Join(" ", notes),
            Errors = own.Count > 0
                ? string.Join(", ", own) + (common is null ? "" : $", and the {common}") + "."
                : common is null ? "" : $"Only the {common}.",
        };
    }

    // ---- Who may call it ----

    private static string Who(Entry entry, HashSet<string?> shared, ReferenceMap map)
    {
        var security = entry.Node["security"] as JsonArray ?? [];
        var schemes = security.OfType<JsonObject>().SelectMany(s => s.Select(p => p.Key)).ToHashSet(StringComparer.Ordinal);
        var guests = security.OfType<JsonObject>().Any(s => s.Count == 0);
        var scope = entry.Node["x-orvano-scope"]?.GetValue<string>();
        var project = shared.Contains(ContractReader.ProjectParameter) ? $" Send [`Orvano-Project`]({BaseUrl}#headers)." : "";
        if (schemes.Count == 0)
        {
            return "Anyone, with no credential." + project;
        }

        if (entry.Surface == Surface.Management)
        {
            var role = entry.Node["x-orvano-role"]?.GetValue<string>();
            var person = schemes.Contains("cliLogin") ? "a console or CLI sign in" : "a console sign in";
            var who = role is null ? Capital(person) + ", for your own account" : $"{Capital(person)} with the role `{role}` or higher";
            if (schemes.Contains("agentToken"))
            {
                var agentScope = entry.Node["x-orvano-agent-scope"]?.GetValue<string>();
                who += agentScope is null or "none" ? ", or any agent token of the project" : $", or an agent token with the scope `{agentScope}`";
            }

            return who + "." + project;
        }

        if (map.Callers.TryGetValue(entry.Node["operationId"]!.GetValue<string>(), out var only))
        {
            var held = scope is null or "none" ? "" : $" with the scope `{scope}`";
            return only switch
            {
                "user" => "Only a signed in user, for themselves." + project,
                "api_key" => $"Only an API key{held}. An agent token is refused." + project,
                _ => $"Only an agent token{held}." + project,
            };
        }

        var key = $"an API key or agent token with the scope `{scope}`";
        var callers = entry.Surface == Surface.Server ? Capital(key) : $"A signed in user, or {key}";
        return callers + (guests ? ". Guests may call it too: rules and settings decide what they get" : "") + "." + project;
    }

    // ---- Body and answer ----

    private object? Body(Entry entry, SortedSet<string> reached)
    {
        if (entry.Node["requestBody"] is not JsonObject request || request["content"] is not JsonObject content)
        {
            return null;
        }

        var media = content.First().Key;
        var schema = content.First().Value!["schema"]!.AsObject();
        if (Reference(schema) is not { } name)
        {
            return new { Sentence = $"The body is raw bytes (`{media}`).", Rows = new List<FieldView>() };
        }

        var form = media == "multipart/form-data";
        var target = _schemas[name]!.AsObject();
        if (target["properties"] is not JsonObject)
        {
            return new { Sentence = "The body is a JSON object with the fields to write.", Rows = new List<FieldView>() };
        }

        return new
        {
            Sentence = form ? "The body is a form (`multipart/form-data`):" : "The body is JSON:",
            Rows = Fields(target, reached, entry.Pointer, request: true),
        };
    }

    private string Answers(Entry entry, SortedSet<string> reached)
    {
        var sentences = new List<string>();
        var cursor = entry.Node["x-orvano-sdk"]!["pagination"]?.GetValue<string>() == "cursor";
        foreach (var (status, node) in entry.Node["responses"]!.AsObject())
        {
            if (!int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code >= 400)
            {
                continue;
            }

            var response = node!.AsObject();
            var sentence = new StringBuilder($"`{status}`");
            if (code == 304)
            {
                sentence.Append(" with no body when `If-None-Match` still matches");
            }
            else if (code == 101)
            {
                sentence.Append(" and the socket is open");
            }
            else if (response["content"] is JsonObject content && content.Count > 0)
            {
                var schema = content.First().Value!["schema"]!.AsObject();
                sentence.Append(" with ").Append(AnswerType(schema, content.First().Key, cursor, entry.Pointer, reached));
            }
            else
            {
                sentence.Append(" with no body");
            }

            var headers = (response["headers"] as JsonObject ?? []).Select(h => h.Key).Where(h => !SharedHeaders.Contains(h)).ToList();
            if (headers.Count > 0)
            {
                sentence.Append(", and the header").Append(headers.Count > 1 ? "s " : " ").Append(Join([.. headers.Select(h => $"`{h}`")], "and"));
            }

            sentences.Add(sentence.ToString());
        }

        return sentences.Count == 0 ? "" : "Answers " + Join(sentences, "or") + ".";
    }

    private string AnswerType(JsonObject schema, string media, bool cursor, string pointer, SortedSet<string> reached)
    {
        if (schema.Count == 0)
        {
            return "a JSON document";
        }

        if (Reference(schema) is not { } name)
        {
            return $"the bytes (`{media}`)";
        }

        if (cursor && _schemas[name]?["properties"]?["data"]?["items"] is JsonObject item)
        {
            return $"[a page](/docs/api/pagination/) of {Type(item, pointer, reached)}";
        }

        return Type(schema, pointer, reached);
    }

    // ---- Objects ----

    private object ObjectView(string name)
    {
        var schema = _schemas[name]!.AsObject();
        var rows = schema["properties"] is JsonObject ? Fields(schema, [], SchemaPrefix + name, request: false) : [];
        var values = schema["enum"] is JsonArray items ? "One of " + string.Join(", ", items.Select(v => $"`{v!.GetValue<string>()}`")) + "." : "";
        return new
        {
            Name = name,
            Description = Text(schema["description"]?.GetValue<string>()),
            Values = values,
            Free = schema["properties"] is null && values.Length == 0,
            Rows = rows,
            Described = rows.Any(r => r.What != "-"),
        };
    }

    private List<FieldView> Fields(JsonObject schema, SortedSet<string> reached, string pointer, bool request)
    {
        var required = (schema["required"] as JsonArray ?? []).Select(r => r!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var rows = new List<FieldView>();
        foreach (var (field, node) in schema["properties"]!.AsObject())
        {
            var value = node!.AsObject();
            var what = What(value, value["description"]?.GetValue<string>(), request && required.Contains(field));
            if (!request && !required.Contains(field))
            {
                what = what == "-" ? "May be left out." : "May be left out. " + what;
            }

            rows.Add(new FieldView($"`{field}`", Type(value, pointer, reached), what));
        }

        return rows;
    }

    private HashSet<string> References(string name)
    {
        if (!_references.TryGetValue(name, out var found))
        {
            var direct = new SortedSet<string>(StringComparer.Ordinal);
            if (_schemas[name]!["properties"] is JsonObject properties)
            {
                foreach (var (_, node) in properties)
                {
                    Type(node!.AsObject(), SchemaPrefix + name, direct);
                }
            }

            found = _references[name] = [.. direct];
        }

        return found;
    }

    // ---- Types ----

    /// <summary>A type in words and links, adding every object and enum it names to <paramref name="reached"/>.</summary>
    private string Type(JsonObject schema, string pointer, SortedSet<string> reached)
    {
        if (schema.Count == 0)
        {
            return "any JSON";
        }

        if (Reference(schema) is { } name)
        {
            return NamedType(name, pointer, reached);
        }

        if (schema["oneOf"] is JsonArray choices)
        {
            var some = choices.OfType<JsonObject>().Where(c => c["type"]?.ToString() != "null").ToList();
            if (some.Count == 1)
            {
                return Type(some[0], pointer, reached) + " or null";
            }
        }

        var types = schema["type"] is JsonArray list ? list.Select(t => t!.GetValue<string>()).ToList() : schema["type"] is JsonValue one ? [one.GetValue<string>()] : [];
        var orNull = types.Remove("null") ? " or null" : "";
        if (types.Count == 1)
        {
            var format = schema["format"]?.GetValue<string>();
            switch (types[0])
            {
                case "string" when schema["enum"] is JsonArray values:
                    return Join([.. values.Where(v => v is not null).Select(v => $"`{v!.GetValue<string>()}`")], "or") + orNull;
                case "string":
                    return format switch { "date-time" => "timestamp", "binary" => "file", _ => "string" } + orNull;
                case "integer" or "number" or "boolean":
                    return types[0] + orNull;
                case "array" when schema["items"] is JsonObject item:
                    return "list of " + Type(item, pointer, reached) + orNull;
                case "object" when schema["properties"] is null:
                    return "JSON object" + orNull;
            }
        }

        _problems.Add(new ContractProblem(_openApiFile, pointer, $"The API reference cannot name this type: {schema.ToJsonString()}."));
        return "unknown";
    }

    private string NamedType(string name, string pointer, SortedSet<string> reached)
    {
        if (_schemas[name] is not JsonObject target)
        {
            _problems.Add(new ContractProblem(_openApiFile, pointer, $"The contract has no schema {name}."));
            return "unknown";
        }

        // An ID says its prefix; another plain string is a string.
        if (target["type"]?.ToString() == "string" && target["enum"] is null)
        {
            var id = IdPattern().Match(target["pattern"]?.GetValue<string>() ?? "");
            return id.Success ? $"ID (`{id.Groups["prefix"].Value}…`)" : "string";
        }

        reached.Add(name);
        return $"[{name}](#{TypeAnchor(name)})";
    }

    /// <summary>The words beside a field: required, the contract's description and its limits.</summary>
    private static string What(JsonObject schema, string? description, bool required)
    {
        var parts = new List<string>();
        if (required)
        {
            parts.Add("Required.");
        }

        if (Text(description) is { Length: > 0 } text)
        {
            parts.Add(text);
        }

        if (schema["format"]?.ToString() == "password")
        {
            parts.Add("A secret.");
        }

        var (minimum, maximum) = (Number(schema["minimum"]), Number(schema["maximum"]));
        if (minimum is not null && maximum is not null)
        {
            parts.Add($"{minimum} to {maximum}.");
        }
        else if (minimum is not null || maximum is not null)
        {
            parts.Add(minimum is not null ? $"At least {minimum}." : $"At most {maximum}.");
        }

        if (Number(schema["maxLength"]) is { } length)
        {
            parts.Add($"At most {length} characters.");
        }

        return parts.Count > 0 ? string.Join(" ", parts) : "-";
    }

    // ---- Small helpers ----

    /// <summary>Contract text as one line of Markdown, escaped, with its code spans kept as they are.</summary>
    internal static string Text(string? text)
    {
        // A span is plain names and punctuation; anything else (a tag, a pipe, a lone backtick) is escaped as text.
        var result = new StringBuilder();
        var line = text ?? "";
        var at = 0;
        foreach (Match span in CodeSpan().Matches(line))
        {
            result.Append(Words(line[at..span.Index])).Append(span.Value);
            at = span.Index + span.Length;
        }

        return result.Append(Words(line[at..])).ToString();

        // One line per call would trim the space beside a span, so the outer spaces are put back.
        static string Words(string part)
        {
            var words = MarkdownCliTarget.Text(part).Replace("`", "\\`", StringComparison.Ordinal);
            return words.Length == 0
                ? part.Length > 0 ? " " : ""
                : (char.IsWhiteSpace(part[0]) ? " " : "") + words.Trim() + (char.IsWhiteSpace(part[^1]) ? " " : "");
        }
    }

    [GeneratedRegex(@"`[^`|<>\\\r\n]+`", RegexOptions.CultureInvariant)]
    private static partial Regex CodeSpan();

    /// <summary>The anchor github-slugger gives a heading of one word: lower case, dots dropped, <c>_</c> kept.</summary>
    internal static string Anchor(string heading) =>
        string.Concat(heading.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ').Select(c => c == ' ' ? '-' : c));

    /// <summary>The anchor of a type's heading, "Name type", so EmailSend never shares one with <c>email.send</c>.</summary>
    private static string TypeAnchor(string name) => Anchor($"{name} type");

    private static List<string> Codes(Entry entry) =>
        [.. (entry.Node["x-orvano-errors"] as JsonArray ?? []).Select(c => c!.GetValue<string>())];

    private static string ErrorLink(string code) => $"[`{code}`]({ErrorsUrl}{code})";

    private static bool Flag(JsonObject node, string name) => node[name] is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    private static string? Number(JsonNode? node) => node?.ToJsonString();

    private static string? Reference(JsonObject schema) =>
        schema["$ref"]?.GetValue<string>() is { } target && target.StartsWith(SchemaPrefix, StringComparison.Ordinal) ? target[SchemaPrefix.Length..] : null;

    private static string? ParameterName(JsonObject parameter) =>
        parameter["$ref"]?.GetValue<string>() is { } target && target.StartsWith(ParameterPrefix, StringComparison.Ordinal) ? target[ParameterPrefix.Length..] : null;

    private static string Name(Surface surface) => surface.ToString().ToLowerInvariant();

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Join(List<string> items, string last) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + $" {last} " + items[^1],
    };

    [GeneratedRegex(@"^\^(?<prefix>[a-z]+_)\[", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
