using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Cli.Core.Operations;

/// <summary>
/// One generated command (spec 0070): its System.CommandLine shape built from an <see cref="OperationSpec"/>, and the
/// run that sends exactly that operation under spec 0031's rules (AC-5 to AC-14).
/// </summary>
internal sealed class OperationCommand
{
    /// <summary>The page size <c>--all</c> asks for (the API's largest).</summary>
    public const int AllPageSize = 200;

    /// <summary>The longest <c>--reason</c> the approval queue keeps (spec 0061).</summary>
    public const int MaxReasonLength = 500;

    private readonly OperationSpec _spec;
    private readonly List<Argument<string>> _arguments = [];
    private readonly List<(FieldSpec Field, Option Option, Option<bool>? Negated)> _query = [];
    private readonly List<(FieldSpec Field, Option Option, Option<bool>? Negated)> _body = [];
    private readonly Option<string?>? _data;
    private readonly Option<int?>? _limit;
    private readonly Option<string?>? _cursor;
    private readonly Option<bool>? _all;
    private readonly Option<bool>? _yes;
    private readonly Option<string?>? _reason;

    private OperationCommand(OperationSpec spec)
    {
        _spec = spec;
        Command = new Command(spec.Command[^1], spec.Summary);
        foreach (var argument in spec.Arguments)
        {
            var built = new Argument<string>(argument.Name) { Description = Described(argument.Description, $"The {argument.Name.Replace('_', ' ')}.") };
            _arguments.Add(built);
            Command.Add(built);
        }

        foreach (var field in spec.Query)
        {
            _query.Add(Field(field));
        }

        if (spec.Body is { } body)
        {
            foreach (var field in body)
            {
                _body.Add(Field(field));
            }

            _data = new Option<string?>("--data") { Description = "The whole request body as JSON: inline, @file.json, or - for standard input. Flags replace its fields." };
            Command.Add(_data);
        }

        if (spec.Paged)
        {
            _limit = new Option<int?>("--limit") { Description = "How many results one page holds, 1 to 200." };
            _cursor = new Option<string?>("--cursor") { Description = "Where the page starts: the next_cursor of the page before." };
            _all = new Option<bool>("--all") { Description = "Read every page and print them as one list." };
            Command.Add(_limit);
            Command.Add(_cursor);
            Command.Add(_all);
        }

        if (spec.Confirm)
        {
            _yes = new Option<bool>("--yes") { Description = "Do it without asking for confirmation." };
            Command.Add(_yes);
        }

        if (spec.Agent is not null)
        {
            _reason = new Option<string?>("--reason") { Description = "Why, for the person who approves it when an agent token runs this (at most 500 characters)." };
            Command.Add(_reason);
        }
    }

    public Command Command { get; }

    /// <summary>Builds the command for <paramref name="spec"/>, its action running through <see cref="Cli.Action"/>.</summary>
    public static Command Create(OperationSpec spec, CliHost host)
    {
        var built = new OperationCommand(spec);
        built.Command.SetAction(Cli.Action(host, built.RunAsync));
        return built.Command;
    }

    private (FieldSpec, Option, Option<bool>?) Field(FieldSpec field)
    {
        var description = Described(field.Description, field.Name.Replace('_', ' ') + ".");
        Option option;
        Option<bool>? negated = null;
        switch (field.Kind)
        {
            case FieldKind.Integer:
                option = new Option<long?>("--" + field.Flag) { Description = description };
                break;
            case FieldKind.Boolean:
                option = new Option<bool>("--" + field.Flag) { Description = description + " Sets it to true.", Arity = ArgumentArity.Zero };
                negated = new Option<bool>("--no-" + field.Flag) { Description = $"Sets {field.Name} to false.", Arity = ArgumentArity.Zero };
                break;
            case FieldKind.StringArray:
                var list = new Option<string[]>("--" + field.Flag)
                {
                    Description = description + " Repeat it for more." + (field.Values.Count > 0 ? " Each one of: " + string.Join(", ", field.Values) + "." : ""),
                    AllowMultipleArgumentsPerToken = false,
                };
                if (field.Values.Count > 0)
                {
                    list.AcceptOnlyFromAmong([.. field.Values]);
                }

                option = list;
                break;
            case FieldKind.Secret:
                option = new Option<string?>("--" + field.Flag + "-file") { Description = description + " A secret: the path of a file that holds it, or - for standard input." };
                break;
            case FieldKind.Json:
                option = new Option<string?>("--" + field.Flag) { Description = description + " JSON: inline, @file.json, or - for standard input." };
                break;
            case FieldKind.Enum:
                var choice = new Option<string?>("--" + field.Flag) { Description = description + " One of: " + string.Join(", ", field.Values) + "." };
                choice.AcceptOnlyFromAmong([.. field.Values]);
                option = choice;
                break;
            default:
                option = new Option<string?>("--" + field.Flag) { Description = description };
                break;
        }

        // A required query parameter is a required flag; a required body field may come from --data instead. An agent's
        // variant sends no query, so there RunAsync asks a person for it once the credential is known.
        option.Required = field.Required && _spec.Agent is null && _spec.Body?.Contains(field) != true;
        if (field.Required && _spec.Agent is not null && _spec.Body?.Contains(field) != true)
        {
            option.Description += " Required, except with an agent token.";
        }

        Command.Add(option);
        if (negated is not null)
        {
            Command.Add(negated);
        }

        return (field, option, negated);
    }

    private static string Described(string description, string fallback) => description.Length > 0 ? description : fallback;

    private async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var spec = _spec;
        var input = new InputReader(context.Host);

        // Everything local first, so a mistake sends nothing (AC-5, AC-6, AC-9, AC-10, AC-12).
        if (context.DryRun && spec.IsChange && !spec.DryRun)
        {
            throw CliErrors.Usage($"orvano {spec.CommandPath} has no dry run.", "This command has no dry run.");
        }

        var all = _all is not null && parse.GetValue(_all);
        var cursor = _cursor is not null ? parse.GetValue(_cursor) : null;
        if (all && cursor is not null)
        {
            throw CliErrors.Usage("--all reads every page from the start, so it takes no --cursor.");
        }

        var limit = _limit is not null ? parse.GetValue(_limit) : null;
        if (limit is < 1 or > AllPageSize)
        {
            throw CliErrors.Usage("--limit must be 1 to 200.");
        }

        var reason = _reason is not null ? parse.GetValue(_reason) : null;
        if (reason is { Length: > MaxReasonLength })
        {
            throw CliErrors.Usage($"--reason is {reason.Length} characters; the most is {MaxReasonLength}.");
        }

        var values = new List<string>();
        for (var i = 0; i < _arguments.Count; i++)
        {
            var value = parse.GetValue(_arguments[i])!;
            if (spec.Arguments[i].Integer && !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            {
                throw CliErrors.Usage($"<{spec.Arguments[i].Name}> must be a whole number, not {value}.");
            }

            values.Add(value);
        }

        var query = Query(parse, cursor, all ? AllPageSize : limit);
        var body = spec.Body is null ? null : Body(parse, input);

        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        var agent = credential.IsAgent && spec.Agent is not null;
        if (!agent && _query.Where(q => q.Field.Required && parse.GetResult(q.Option) is null).Select(q => q.Field.Flag).FirstOrDefault() is { } missing)
        {
            throw CliErrors.Usage($"Option '--{missing}' is required.");
        }

        using var api = context.Api(instance, credential);
        ProjectRef? project = null;
        if (spec.NeedsProject)
        {
            project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        }

        var method = agent ? spec.Agent!.Method : spec.Method;
        var path = Path(agent ? spec.Agent!.Path : spec.Path, values);
        if (agent)
        {
            // The agent variant only asks a person, so it asks no confirmation of its own (AC-12), and it takes only
            // the reason: the person operation's query (a delete's confirm, spec 0094) is not its to send.
            body = new JsonObject { ["reason"] = reason };
            query = new QueryString();
        }
        else if (spec.Confirm && !context.DryRun && !(_yes is not null && parse.GetValue(_yes)))
        {
            Confirm(context, input, values);
        }

        var options = new CallOptions
        {
            Project = project?.Id,
            DryRun = context.DryRun && spec.IsChange,
            Idempotent = spec.IsChange && (agent || spec.IdempotencyKey),
            Retry = !spec.IsChange || agent || spec.IdempotencyKey,
        };

        var output = new OperationOutput(context, spec);
        if (all)
        {
            output.All(await AllPagesAsync(api, path, query, options, cancellationToken).ConfigureAwait(false));
            return;
        }

        var answer = await SendAsync(api, method, path + query.Build(null), body, options, cancellationToken).ConfigureAwait(false);
        if (agent && !options.DryRun && PendingApproval(answer.Text) is { } pending)
        {
            throw CliErrors.ApprovalRequested($"orvano {spec.CommandPath} {string.Join(' ', values)}".TrimEnd(), pending);
        }

        if (spec.SecretResponse && !credential.IsAgent && !options.DryRun)
        {
            context.Output.Notice("This answer holds a secret you can see only now. Store it somewhere safe.");
        }

        output.Print(answer, options.DryRun, paged: spec.Paged);
    }

    /// <summary>The query flags given, plus the page's <c>limit</c> and <c>cursor</c>.</summary>
    private QueryString Query(ParseResult parse, string? cursor, int? limit)
    {
        var query = new QueryString();
        foreach (var (field, option, negated) in _query)
        {
            switch (field.Kind)
            {
                case FieldKind.Integer when parse.GetValue((Option<long?>)option) is { } number:
                    query.Add(field.Name, number.ToString(CultureInfo.InvariantCulture));
                    break;
                case FieldKind.Boolean:
                    if (Flag(parse, field, (Option<bool>)option, negated!) is { } on)
                    {
                        query.Add(field.Name, on ? "true" : "false");
                    }

                    break;
                case FieldKind.StringArray when parse.GetValue((Option<string[]>)option) is { Length: > 0 } items:
                    foreach (var item in items)
                    {
                        query.Add(field.Name, item);
                    }

                    break;
                case FieldKind.String or FieldKind.Enum or FieldKind.Json when parse.GetValue((Option<string?>)option) is { } text:
                    query.Add(field.Name, text);
                    break;
            }
        }

        if (limit is { } size)
        {
            query.Add("limit", size.ToString(CultureInfo.InvariantCulture));
        }

        if (cursor is not null)
        {
            query.Add("cursor", cursor);
        }

        return query;
    }

    /// <summary>The body: <c>--data</c>, then each body flag given replacing its field (AC-5, AC-6).</summary>
    private JsonObject Body(ParseResult parse, InputReader input)
    {
        var body = new JsonObject();
        if (_data is not null && parse.GetValue(_data) is { } data)
        {
            var (text, inline) = input.Value("--data", data);
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                throw CliErrors.InputInvalid("--data is not valid JSON.", "Give a JSON object, such as {\"name\": \"value\"}.");
            }

            body = node as JsonObject ?? throw CliErrors.InputInvalid("--data must be a JSON object.", "Give a JSON object, such as {\"name\": \"value\"}.");
            if (inline)
            {
                foreach (var secret in _body.Where(b => b.Field.Kind == FieldKind.Secret))
                {
                    if (body[secret.Field.Name] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                    {
                        throw CliErrors.InputInvalid($"--data holds {secret.Field.Name}, a secret, on the command line.",
                            $"Pass {secret.Field.Name} from a file: --{secret.Field.Flag}-file <path>");
                    }
                }
            }
        }

        foreach (var (field, option, negated) in _body)
        {
            switch (field.Kind)
            {
                case FieldKind.Integer when parse.GetValue((Option<long?>)option) is { } number:
                    body[field.Name] = number;
                    break;
                case FieldKind.Boolean:
                    if (Flag(parse, field, (Option<bool>)option, negated!) is { } on)
                    {
                        body[field.Name] = on;
                    }

                    break;
                case FieldKind.StringArray when parse.GetValue((Option<string[]>)option) is { Length: > 0 } items:
                    body[field.Name] = new JsonArray([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]);
                    break;
                case FieldKind.Secret when parse.GetValue((Option<string?>)option) is { } file:
                    body[field.Name] = input.Secret($"--{field.Flag}-file", file);
                    break;
                case FieldKind.Json when parse.GetValue((Option<string?>)option) is { } json:
                    var (text, _) = input.Value("--" + field.Flag, json);
                    try
                    {
                        body[field.Name] = JsonNode.Parse(text);
                    }
                    catch (JsonException)
                    {
                        throw CliErrors.Usage($"--{field.Flag} is not valid JSON.", $"Give --{field.Flag} as JSON, such as {{\"key\": \"value\"}} or [\"a\", \"b\"].");
                    }

                    break;
                case FieldKind.String or FieldKind.Enum when parse.GetValue((Option<string?>)option) is { } given:
                    body[field.Name] = given;
                    break;
            }
        }

        return body;
    }

    /// <summary>A boolean flag: true, false or not given; both forms at once is a usage error.</summary>
    private static bool? Flag(ParseResult parse, FieldSpec field, Option<bool> on, Option<bool> off)
    {
        var yes = parse.GetValue(on);
        var no = parse.GetValue(off);
        if (yes && no)
        {
            throw CliErrors.Usage($"--{field.Flag} and --no-{field.Flag} say opposite things; give one.");
        }

        return yes ? true : no ? false : null;
    }

    /// <summary>The path with each argument escaped into its place (AC-5).</summary>
    private string Path(string template, List<string> values)
    {
        var path = template;
        for (var i = 0; i < _spec.Arguments.Count; i++)
        {
            path = path.Replace("{" + _spec.Arguments[i].Name + "}", Uri.EscapeDataString(values[i]), StringComparison.Ordinal);
        }

        return path;
    }

    /// <summary>
    /// AC-11: asks for the last argument, or for the command word before the verb when the command takes none, and
    /// refuses without a person to answer.
    /// </summary>
    private void Confirm(CliContext context, InputReader input, List<string> values)
    {
        var expected = values.Count > 0 ? values[^1] : _spec.Command.Count > 1 ? _spec.Command[^2] : _spec.Command[^1];
        var what = $"orvano {_spec.CommandPath}{(values.Count > 0 ? " " + string.Join(' ', values) : "")}";
        if (!context.Interactive || input.ReadStdin)
        {
            throw CliErrors.NotConfirmed(what, asked: false);
        }

        var typed = context.Ask($"{what} cannot be undone. Type {expected} to confirm: ");
        if (typed?.Trim() != expected)
        {
            throw CliErrors.NotConfirmed(what, asked: true);
        }
    }

    private static Task<RawAnswer> SendAsync(ApiClient api, string method, string path, JsonObject? body, CallOptions options, CancellationToken cancellationToken)
    {
        var json = body?.ToJsonString();
        return api.RawAsync(new HttpMethod(method), path, json is null ? null : () => new StringContent(json, Encoding.UTF8, "application/json"), options, cancellationToken);
    }

    /// <summary>AC-10: every page with the largest size, as one list.</summary>
    private static async Task<JsonArray> AllPagesAsync(ApiClient api, string path, QueryString query, CallOptions options, CancellationToken cancellationToken)
    {
        var all = new JsonArray();
        string? cursor = null;
        do
        {
            var answer = await api.RawAsync(HttpMethod.Get, path + query.Build(cursor), null, options, cancellationToken).ConfigureAwait(false);
            var page = OperationOutput.ParseObject(answer, api.BaseUrl);
            if (page["data"] is not JsonArray items)
            {
                throw CliErrors.Unexpected($"The answer from {api.BaseUrl} is not a page.", answer.Status);
            }

            foreach (var item in items.ToList())
            {
                items.Remove(item);
                all.Add(item);
            }

            cursor = page["next_cursor"] is JsonValue next && next.TryGetValue<string>(out var text) ? text : null;
        }
        while (cursor is not null);

        return all;
    }

    /// <summary>The approval an agent's request answers with (<c>{"pending_approval": {...}}</c>), if it is one.</summary>
    private static PendingApproval? PendingApproval(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject answer && answer["pending_approval"] is JsonObject pending
                && pending["id"]?.GetValue<string>() is { } id && pending["status"]?.GetValue<string>() is { } status
                && pending["expires_at"]?.GetValue<string>() is { } expires)
            {
                return new PendingApproval(id, status, DateTimeOffset.Parse(expires, CultureInfo.InvariantCulture));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
        }

        return null;
    }
}

/// <summary>The query string of a generated call, in flag order, every name and value escaped.</summary>
internal sealed class QueryString
{
    private readonly List<KeyValuePair<string, string>> _pairs = [];

    public void Add(string name, string value) => _pairs.Add(new(name, value));

    /// <summary>The text after the path, with <paramref name="cursor"/> replacing any cursor given.</summary>
    public string Build(string? cursor)
    {
        var pairs = cursor is null ? _pairs : [.. _pairs.Where(p => p.Key != "cursor"), new("cursor", cursor)];
        return pairs.Count == 0 ? "" : "?" + string.Join('&', pairs.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    }
}
