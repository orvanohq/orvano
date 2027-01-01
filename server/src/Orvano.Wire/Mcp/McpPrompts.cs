using System.Globalization;
using System.Text;

namespace Orvano.Wire.Mcp;

/// <summary>One argument of a prompt.</summary>
/// <param name="Name">The argument name.</param>
/// <param name="Description">What it is, written for a person picking a prompt.</param>
/// <param name="Required">Whether it must be sent.</param>
/// <param name="MaxLength">The longest value, or null.</param>
/// <param name="Values">The values it may take, or null for free text.</param>
/// <param name="RequestId">Whether the value must be a <c>req_</c> ID.</param>
public sealed record McpPromptArgument(string Name, string Description, bool Required, int? MaxLength = null, IReadOnlyList<string>? Values = null, bool RequestId = false);

/// <summary>One prompt (spec 0069, "Prompt table").</summary>
/// <param name="Name">The prompt name.</param>
/// <param name="Title">A short title for people.</param>
/// <param name="Description">What it starts.</param>
/// <param name="Arguments">Its arguments, in order.</param>
/// <param name="Scopes">The scopes its steps need; a token without one gets the scope line.</param>
public sealed record McpPromptShape(string Name, string Title, string Description, IReadOnlyList<McpPromptArgument> Arguments, IReadOnlyList<string> Scopes);

/// <summary>
/// The MCP prompts (spec 0069, AC-13 to AC-19): four fixed texts that walk an agent through a job and name the tools and
/// resources to use. A prompt reads nothing. Pure, so the CLI's local MCP server (feature 78) serves the same prompts.
/// </summary>
public static class McpPrompts
{
    /// <summary>The longest <c>idea</c>.</summary>
    public const int MaxIdea = 2_000;

    /// <summary>The longest <c>methods</c>.</summary>
    public const int MaxMethods = 200;

    /// <summary>The longest <c>notes</c>.</summary>
    public const int MaxNotes = 1_000;

    /// <summary>The <c>framework</c> values.</summary>
    public static readonly IReadOnlyList<string> Frameworks = ["next", "flutter", "typescript", "dart"];

    private static readonly Dictionary<string, (string Label, string Sdk)> FrameworkInfo = new(StringComparer.Ordinal)
    {
        ["next"] = ("Next.js", "sdks/nextjs"),
        ["flutter"] = ("Flutter", "sdks/flutter"),
        ["typescript"] = ("TypeScript", "sdks/typescript"),
        ["dart"] = ("Dart", "sdks/dart"),
    };

    private const string FrameworkDescription = "The app's framework: next, flutter, typescript or dart.";

    /// <summary><c>add_auth</c>.</summary>
    public static readonly McpPromptShape AddAuth = new("add_auth", "Add sign in to the app",
        "Add sign up and sign in to the app with Orvano Auth: the steps and the tools to use.",
        [
            new("framework", FrameworkDescription, false, Values: Frameworks),
            new("methods", "The sign in methods you want, for example password, magic_link, passcode, google, apple.", false, MaxMethods),
        ],
        ["auth.read", "auth.write"]);

    /// <summary><c>debug_request</c>.</summary>
    public static readonly McpPromptShape DebugRequest = new("debug_request", "Debug a failed request",
        "Find out why a request failed and fix it, starting from its request ID.",
        [
            new("request_id", "The failed request's ID (req_...), from its error answer or the Orvano-Request-Id header.", true, RequestId: true),
            new("notes", "What you saw, in a few words.", false, MaxNotes),
        ],
        ["logs.read"]);

    /// <summary><c>design_schema</c>.</summary>
    public static readonly McpPromptShape DesignSchema = new("design_schema", "Design the database tables",
        "Design or change the project's tables and their permission rules, one planned migration at a time.",
        [new("idea", "What the app stores and who may read or change it.", true, MaxIdea)],
        ["database.read", "database.write"]);

    /// <summary><c>scaffold_app</c>.</summary>
    public static readonly McpPromptShape ScaffoldApp = new("scaffold_app", "Build an app on Orvano",
        "Start building an app for this project: the order of work, the tools to use and the SDK guide for your framework.",
        [
            new("framework", FrameworkDescription, true, Values: Frameworks),
            new("idea", "What the app does, in a few sentences.", false, MaxIdea),
        ],
        ["database.read", "database.write", "storage.write"]);

    /// <summary>Every prompt, in name order.</summary>
    public static IReadOnlyList<McpPromptShape> All { get; } = [AddAuth, DebugRequest, DesignSchema, ScaffoldApp];

    /// <summary>Every tool name the texts mention; a test checks each is a real tool.</summary>
    public static IReadOnlyList<string> MentionedTools { get; } =
    [
        "get_project_overview", "get_doc", "search_docs", "plan_migration", "apply_migration", "set_table_permissions", "create_bucket",
        "generate_types", "explain_error", "get_auth_config", "configure_auth", "create_test_user", "describe_schema", "get_logs", "get_skill",
    ];

    /// <summary>The prompt named <paramref name="name"/>, or null.</summary>
    public static McpPromptShape? Find(string? name) => All.FirstOrDefault(p => p.Name == name);

    /// <summary>
    /// Checks <paramref name="arguments"/> against <paramref name="prompt"/> (AC-18): no undeclared argument, every required
    /// one present and not blank, values in their set, within their length and, for a request ID, a valid <c>req_</c> ID.
    /// A blank optional argument counts as not sent. Answers the values to fill, or the error message, which names the
    /// argument and the rule and never the value.
    /// </summary>
    public static bool Check(McpPromptShape prompt, IReadOnlyDictionary<string, string>? arguments, out IReadOnlyDictionary<string, string> values, out string? error)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var given = arguments ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        values = kept;
        foreach (var name in given.Keys.Order(StringComparer.Ordinal))
        {
            if (prompt.Arguments.All(a => a.Name != name))
            {
                error = $"The prompt {prompt.Name} takes no argument named {Shown(name)}. It takes: {string.Join(", ", prompt.Arguments.Select(a => a.Name))}.";
                return false;
            }
        }

        foreach (var argument in prompt.Arguments)
        {
            var value = given.TryGetValue(argument.Name, out var sent) ? sent?.Trim() : null;
            if (string.IsNullOrEmpty(value))
            {
                if (argument.Required)
                {
                    error = $"The argument {argument.Name} is required: {argument.Description}";
                    return false;
                }

                continue;
            }

            if (argument.Values is { } allowed && !allowed.Contains(value))
            {
                error = $"The argument {argument.Name} is one of {string.Join(", ", allowed)}.";
                return false;
            }

            if (argument.MaxLength is { } max && value.Length > max)
            {
                error = $"The argument {argument.Name} is at most {max} characters.";
                return false;
            }

            if (argument.RequestId && !Ids.RequestId.TryParse(value, null, out _))
            {
                error = $"The argument {argument.Name} is a request ID: req_ and 26 characters.";
                return false;
            }

            kept[argument.Name] = value;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// The prompt's text with <paramref name="values"/> filled (checked by <see cref="Check"/>), then the scope line when
    /// <paramref name="scopes"/> lack any of the prompt's scopes (AC-19).
    /// </summary>
    public static string Render(McpPromptShape prompt, IReadOnlyDictionary<string, string> values, IReadOnlyCollection<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(scopes);
        var text = prompt.Name switch
        {
            "scaffold_app" => ScaffoldAppText(values),
            "add_auth" => AddAuthText(values),
            "design_schema" => DesignSchemaText(values),
            "debug_request" => DebugRequestText(values),
            _ => throw new ArgumentOutOfRangeException(nameof(prompt), prompt.Name, "No such prompt."),
        };

        var missing = prompt.Scopes.Where(s => !scopes.Contains(s)).ToList();
        if (missing.Count > 0)
        {
            text += $"\n\nThis token lacks {Join(missing)}, which these steps need; ask a person to issue a token with them.";
        }

        return text;
    }

    private static string ScaffoldAppText(IReadOnlyDictionary<string, string> values)
    {
        var (label, sdk) = FrameworkInfo[values["framework"]];
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Build a {label} app on this Orvano project.");
        if (values.TryGetValue("idea", out var idea))
        {
            text.Append(CultureInfo.InvariantCulture, $" The idea: {idea}");
        }

        text.Append(CultureInfo.InvariantCulture, $"""


            Work in this order:
            1. Read the skill orvano-quickstart with get_skill, and the skill for each part you build.
            2. Read the resource orvano://project/config (or call get_project_overview) to see what the project already has and what your token may do.
            3. Read the {label} SDK guide: call get_doc with the slug {sdk}. Call search_docs for anything it does not cover.
            4. Design the tables with plan_migration, read each plan's warnings, then apply it with apply_migration. The design_schema prompt walks through it.
            5. Set each table's rules with set_table_permissions. A table with no rules is closed: nobody may read its rows.
            6. Create buckets with create_bucket when the app stores files.
            7. Run generate_types (lang ts or dart) and use the types in the app's code.
            8. Add sign up and sign in. The add_auth prompt walks through it.

            Rules:
            - App code holds only the server URL and the project ID, and signs users in with the SDK.
            - Never put an agent token, an API key or a function secret in app code or in a file the app ships.
            - Every tool that changes something takes dry_run: true to preview the change first.
            - A refused call answers a code, a hint and a request ID; follow the hint, or call explain_error with the request ID.
            """);
        return text.ToString();
    }

    private static string AddAuthText(IReadOnlyDictionary<string, string> values)
    {
        var known = values.TryGetValue("framework", out var framework) ? FrameworkInfo[framework] : default;
        var label = known.Label ?? "your framework";
        var sdkStep = known.Sdk is null
            ? "4. Use the SDK's sign up, sign in, sign out and session calls; find the SDK guide for your framework with search_docs."
            : $"4. Use the SDK's sign up, sign in, sign out and session calls; read the {label} SDK guide with get_doc and the slug {known.Sdk}.";
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Add sign up and sign in to this {label} app with Orvano Auth.");
        if (values.TryGetValue("methods", out var methods))
        {
            text.Append(CultureInfo.InvariantCulture, $" Methods wanted: {methods}");
        }

        text.Append(CultureInfo.InvariantCulture, $"""


            Steps:
            1. Call get_auth_config to see which sign in methods are on now.
            2. Turn on the methods the app needs with configure_auth. A token without the admin scope cannot: then ask a person to turn them on, and say which switches.
            3. Read the guides you need with get_doc: start/password-sign-in, start/passwordless-sign-in and start/google-and-apple-sign-in. A person sets the Google and Apple keys in the console.
            {sdkStep}
            5. Email links and sign in redirects return only to a registered web origin or app scheme: a person adds it in the console under Platforms.
            6. Make a test user with create_test_user and sign in with it.
            7. Table rules that name users or owner now apply to signed in users; check them with describe_schema.
            """);
        return text.ToString();
    }

    private static string DesignSchemaText(IReadOnlyDictionary<string, string> values) => $"""
        Design the database tables for this idea: {values["idea"]}

        Steps:
        1. Read the resource orvano://databases, then orvano://databases/<name>/schema (or call describe_schema with the database, default unless you were told another) to see the tables that exist.
        2. Name tables and columns in snake_case. Orvano gives every table the system columns id, created_at, updated_at and owner_id; do not add them.
        3. Pick column types and relations from the guide: call get_doc with the slug database/tables-and-migrations.
        4. Plan one change at a time with plan_migration, read its warnings and confirm, then apply it with apply_migration. A plan that drops data waits for a person's approval.
        5. Set each table's rules with set_table_permissions, using the principals guests, users, owner and label:<name>. Read database/permissions with get_doc first.
        6. Finish with generate_types so the app's code uses the new tables.
        """;

    private static string DebugRequestText(IReadOnlyDictionary<string, string> values)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Find out why the request {values["request_id"]} failed and fix the cause.");
        if (values.TryGetValue("notes", out var notes))
        {
            text.Append(CultureInfo.InvariantCulture, $" What the person saw: {notes}");
        }

        text.Append("""


            Steps:
            1. Call explain_error with that request ID and read its summary, its error's hint and any function lines.
            2. For a db. error code, call describe_schema (it needs the scope database.read) to check the table, its columns and its rules.
            3. For auth.scope_required or auth.role_required, the token or its issuer lacks the right: tell the person which one.
            4. Call get_logs around the request's time to see what came before it.
            5. Fix the cause, then retry the call once. Never retry a change that may have committed without reading first.
            """);
        return text.ToString();
    }

    private static string Join(List<string> items) => items.Count switch
    {
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    // An undeclared argument's name is the client's own text: shown only when it is a plain short word.
    private static string Shown(string name) =>
        name.Length is > 0 and <= 40 && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') ? name : "that";
}
