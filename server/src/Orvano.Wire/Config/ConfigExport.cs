using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Wire.Config;

/// <summary>
/// What the project answered for each part of <c>orvano.json</c> (spec 0075, *Reads*), as the API's JSON. A part left
/// <see langword="null"/> was not read (not managed, or the credential may not read it).
/// </summary>
public sealed class ConfigAnswers
{
    /// <summary><c>sign_in_methods.get</c>.</summary>
    public JsonObject? SignInMethods { get; init; }

    /// <summary><c>security_settings.get</c>.</summary>
    public JsonObject? Security { get; init; }

    /// <summary>Every <c>oauth_provider.list</c> entry, configured or not.</summary>
    public IReadOnlyList<JsonObject>? OAuthProviders { get; init; }

    /// <summary>Every <c>platform.list</c> entry.</summary>
    public IReadOnlyList<JsonObject>? Platforms { get; init; }

    /// <summary>Every <c>bucket.list</c> entry.</summary>
    public IReadOnlyList<JsonObject>? Buckets { get; init; }

    /// <summary>
    /// Every <c>project_database.list</c> entry, <c>default</c> included (spec 0094, AC-23); the export leaves
    /// <c>default</c> out.
    /// </summary>
    public IReadOnlyList<JsonObject>? Databases { get; init; }

    /// <summary>Whether the migration history was read (the files themselves are <c>orvano db pull</c>'s).</summary>
    public bool Database { get; init; }

    /// <summary>Every <c>room_rule.list</c> entry.</summary>
    public IReadOnlyList<JsonObject>? Rooms { get; init; }

    /// <summary>Every email topic.</summary>
    public IReadOnlyList<JsonObject>? Topics { get; init; }

    /// <summary>Every email template, each as its <c>get</c> answers (with its bodies).</summary>
    public IReadOnlyList<JsonObject>? Templates { get; init; }

    /// <summary>Every <c>function.list</c> entry, each with its <c>function_trigger.list</c> entries added as <c>triggers</c>.</summary>
    public IReadOnlyList<JsonObject>? Functions { get; init; }

    /// <summary>Every <c>secret.list</c> entry.</summary>
    public IReadOnlyList<JsonObject>? Secrets { get; init; }

    /// <summary>Every <c>webhook.list</c> entry.</summary>
    public IReadOnlyList<JsonObject>? Webhooks { get; init; }
}

/// <summary>The document <c>orvano pull</c> writes, and the environment variables its values now come from.</summary>
/// <param name="Document">The <c>orvano.json</c> document.</param>
/// <param name="Env">Each variable a value was written as, such as <c>GOOGLE_CLIENT_SECRET</c>, in document order.</param>
public sealed record ConfigExportResult(JsonObject Document, IReadOnlyList<string> Env);

/// <summary>
/// Turns the project's read answers into the <c>orvano.json</c> document (spec 0075, AC-6). Pure: the same answers give
/// the same bytes. The per entry shapes are public because the CLI's diff compares the file with the project in this
/// same shape, so pull, plan and the MCP resource can never disagree about what a field means.
/// </summary>
public static class ConfigExport
{
    /// <summary>The variable a configured Google provider's secret is written as.</summary>
    public const string GoogleSecretEnv = "GOOGLE_CLIENT_SECRET";

    /// <summary>The variable a configured Apple provider's key is written as.</summary>
    public const string ApplePrivateKeyEnv = "APPLE_PRIVATE_KEY";

    /// <summary>The prefix of the variables webhook URLs with user info or a query are written as.</summary>
    public const string WebhookUrlEnv = "WEBHOOK_URL_";

    /// <summary>The name of the database every project has, which <c>databases</c> never lists in an export.</summary>
    public const string DefaultDatabase = "default";

    /// <summary>The <c>database</c> section's only value.</summary>
    public const string MigrationsFolder = "orvano/migrations";

    /// <summary>The seven auth limits, in the API's order.</summary>
    public static IReadOnlyList<string> LimitNames { get; } =
        ["sign_in_per_ip", "sign_up_per_ip", "sign_up_per_email", "email_per_ip", "email_per_email", "passcode_per_email", "oauth_start_per_ip"];

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The document for <paramref name="answers"/>: every part read, every field the format has.</summary>
    public static ConfigExportResult Build(ConfigAnswers answers)
    {
        ArgumentNullException.ThrowIfNull(answers);
        var env = new List<string>();
        var document = new JsonObject { ["$schema"] = ConfigSchema.Id, ["version"] = 1 };

        var auth = new JsonObject();
        if (answers.SignInMethods is { } methods)
        {
            auth["sign_in_methods"] = SignInMethods(methods);
        }

        if (answers.Security is { } security)
        {
            auth["security"] = Security(security);
        }

        if (answers.OAuthProviders is { } providers)
        {
            var map = new JsonObject();
            foreach (var provider in providers.Where(p => Bool(p, "configured")).OrderBy(p => Text(p, "provider"), StringComparer.Ordinal))
            {
                var name = Text(provider, "provider")!;
                var shaped = OAuthProvider(provider);
                if (Bool(provider, "has_secret"))
                {
                    var (field, variable) = name == "apple" ? ("apple_private_key", ApplePrivateKeyEnv) : ("client_secret", GoogleSecretEnv);
                    shaped[field] = EnvRef(variable);
                    env.Add(variable);
                }

                map[name] = shaped;
            }

            auth["oauth_providers"] = map;
        }

        if (auth.Count > 0)
        {
            document["auth"] = auth;
        }

        if (answers.Platforms is { } platforms)
        {
            document["platforms"] = new JsonArray([.. platforms.Select(Platform).OrderBy(p => Text(p, "type"), StringComparer.Ordinal)
                .ThenBy(p => Text(p, "identifier"), StringComparer.Ordinal)]);
        }

        if (answers.Buckets is { } buckets)
        {
            document["storage"] = new JsonObject { ["buckets"] = Map(buckets, "name", Bucket) };
        }

        if (answers.Databases is { } databases)
        {
            document["databases"] = new JsonArray([.. databases.Where(d => Text(d, "name") is { } name && name != DefaultDatabase)
                .OrderBy(d => Text(d, "name"), StringComparer.Ordinal).Select(d => (JsonNode)Database(d))]);
        }

        if (answers.Database)
        {
            document["database"] = new JsonObject { ["migrations"] = MigrationsFolder };
        }

        if (answers.Rooms is { } rooms)
        {
            document["realtime"] = new JsonObject { ["rooms"] = Map(rooms, "prefix", Room) };
        }

        var email = new JsonObject();
        if (answers.Topics is { } topics)
        {
            email["topics"] = Map(topics, "key", Topic);
        }

        if (answers.Templates is { } templates)
        {
            email["templates"] = Map(templates, "key", Template);
        }

        if (email.Count > 0)
        {
            document["email"] = email;
        }

        if (answers.Functions is { } functions)
        {
            document["functions"] = Map(functions, "name", Function);
        }

        if (answers.Secrets is { } secrets)
        {
            document["secrets"] = new JsonArray([.. secrets.Select(s => Text(s, "name")!).Order(StringComparer.Ordinal).Select(n => (JsonNode)n)]);
        }

        if (answers.Webhooks is { } webhooks)
        {
            var list = new JsonArray();
            var n = 0;
            foreach (var hook in webhooks.Select(Webhook).OrderBy(w => Text(w, "url"), StringComparer.Ordinal))
            {
                if (ConfigSecrets.NeedsEnv(Text(hook, "url")!))
                {
                    var variable = WebhookUrlEnv + (++n).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    hook["url"] = EnvRef(variable);
                    env.Add(variable);
                }

                list.Add((JsonNode)hook);
            }

            document["webhooks"] = list;
        }

        return new ConfigExportResult(document, env);
    }

    /// <summary>The file's bytes: two space indent, <c>\n</c> line ends, one trailing newline.</summary>
    public static string Write(JsonNode document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.ToJsonString(Indented) + "\n";
    }

    /// <summary>The canonical compact JSON of <paramref name="node"/>: keys sorted by ordinal, no spaces (for hashes).</summary>
    public static string Canonical(JsonNode? node)
    {
        var builder = new StringBuilder();
        Append(node, builder);
        return builder.ToString();
    }

    /// <summary><c>sign_in_methods.get</c> in file shape.</summary>
    public static JsonObject SignInMethods(JsonObject body) => Pick(body, "password", "magic_link", "passcode", "sign_up");

    /// <summary><c>security_settings.get</c> in file shape: plain values, every limit.</summary>
    public static JsonObject Security(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var limits = new JsonObject();
        foreach (var name in LimitNames)
        {
            if ((body["limits"] as JsonObject)?[name] is JsonObject limit)
            {
                limits[name] = Pick(limit, "max", "window_seconds");
            }
        }

        var shaped = new JsonObject { ["limits"] = limits };
        if (body["sign_in_lock"] is JsonObject signInLock)
        {
            shaped["sign_in_lock"] = Pick(signInLock, "max_failures", "window_seconds");
        }

        shaped["password_min_length"] = (body["password_min_length"] as JsonObject)?["value"]?.DeepClone();
        shaped["breached_password_check"] = (body["breached_password_check"] as JsonObject)?["value"]?.DeepClone();
        return shaped;
    }

    /// <summary>An OAuth provider in file shape, without its secret (which is never read back).</summary>
    public static JsonObject OAuthProvider(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Text(body, "provider") == "apple"
            ? Sorted(Pick(body, "enabled", "client_id", "apple_team_id", "apple_key_id", "native_client_ids"), "native_client_ids")
            : Sorted(Pick(body, "enabled", "client_id", "native_client_ids"), "native_client_ids");
    }

    /// <summary>A platform in file shape.</summary>
    public static JsonObject Platform(JsonObject body) => Pick(body, "type", "name", "identifier");

    /// <summary>A bucket in file shape.</summary>
    public static JsonObject Bucket(JsonObject body)
    {
        var shaped = Sorted(Pick(body, "max_file_size", "allowed_mime_types", "public"), "allowed_mime_types");
        if (body["rules"] is JsonObject rules)
        {
            shaped["rules"] = Sorted(Pick(rules, "read", "create", "update", "delete"), "read", "create", "update", "delete");
        }

        return shaped;
    }

    /// <summary>A database in file shape: <c>{name, type}</c> (spec 0094, AC-23).</summary>
    public static JsonObject Database(JsonObject body) => Pick(body, "name", "type");

    /// <summary>A room rule in file shape.</summary>
    public static JsonObject Room(JsonObject body) => Sorted(Pick(body, "join", "send"), "join", "send");

    /// <summary>An email topic in file shape.</summary>
    public static JsonObject Topic(JsonObject body) => Pick(body, "name", "description", "self_service");

    /// <summary>An email template (its <c>get</c> answer) in file shape.</summary>
    public static JsonObject Template(JsonObject body) => Pick(body, "name", "description", "subject", "text", "html");

    /// <summary>A function in file shape, with its <c>triggers</c> when the answer carries them. <c>source</c> is local only.</summary>
    public static JsonObject Function(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var shaped = Sorted(Pick(body, "runtime", "timeout_ms", "memory_mb", "concurrency", "invoke"), "invoke");
        if (body["triggers"] is JsonArray triggers)
        {
            shaped["triggers"] = new JsonArray([.. triggers.OfType<JsonObject>().Select(Trigger).OrderBy(TriggerKey, StringComparer.Ordinal)]);
        }

        return shaped;
    }

    /// <summary>A trigger in file shape: an event trigger without <c>cron</c>, a cron trigger without <c>events</c>.</summary>
    public static JsonObject Trigger(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Text(body, "kind") == "cron"
            ? Pick(body, "kind", "cron", "time_zone", "description", "enabled")
            : Sorted(Pick(body, "kind", "events", "description", "enabled"), "events");
    }

    /// <summary>
    /// A trigger's identity (spec 0075, *File format*): <c>event</c> with its events as a set, or <c>cron</c> with its line
    /// and time zone (<c>UTC</c> when left out). Works on a file entry or a file shaped answer.
    /// </summary>
    public static string TriggerKey(JsonObject trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return Text(trigger, "kind") == "cron"
            ? $"cron {Text(trigger, "cron")} {Text(trigger, "time_zone") ?? "UTC"}"
            : $"event {string.Join(' ', (trigger["events"] as JsonArray ?? []).Select(e => e?.GetValue<string>() ?? "").Order(StringComparer.Ordinal))}";
    }

    /// <summary>A webhook in file shape, its URL as the server keeps it.</summary>
    public static JsonObject Webhook(JsonObject body) => Sorted(Pick(body, "url", "events", "description", "enabled"), "events");

    /// <summary><c>{"env": "NAME"}</c>.</summary>
    public static JsonObject EnvRef(string name) => new() { ["env"] = name };

    /// <summary>A copy of <paramref name="source"/> with only <paramref name="fields"/>, in that order, each when present.</summary>
    public static JsonObject Pick(JsonObject source, params string[] fields)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(fields);
        var picked = new JsonObject();
        foreach (var field in fields)
        {
            if (source.TryGetPropertyValue(field, out var value))
            {
                picked[field] = value?.DeepClone();
            }
        }

        return picked;
    }

    /// <summary>A list of strings sorted by ordinal, as every list compared as a set is written.</summary>
    public static JsonArray SortedList(JsonNode? list) =>
        new([.. (list as JsonArray ?? []).Select(v => v?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).Select(v => (JsonNode)v)]);

    private static JsonObject Sorted(JsonObject shaped, params string[] lists)
    {
        foreach (var list in lists)
        {
            if (shaped[list] is JsonArray array)
            {
                shaped[list] = SortedList(array);
            }
        }

        return shaped;
    }

    private static JsonObject Map(IReadOnlyList<JsonObject> entries, string key, Func<JsonObject, JsonObject> shape)
    {
        var map = new JsonObject();
        foreach (var entry in entries.OrderBy(e => Text(e, key), StringComparer.Ordinal))
        {
            map[Text(entry, key)!] = shape(entry);
        }

        return map;
    }

    private static string? Text(JsonObject source, string field) =>
        source[field] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool Bool(JsonObject source, string field) =>
        source[field] is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    private static void Append(JsonNode? node, StringBuilder builder)
    {
        switch (node)
        {
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonValue.Create(key).ToJsonString()).Append(':');
                    Append(value, builder);
                }

                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    Append(array[i], builder);
                }

                builder.Append(']');
                break;
            case null:
                builder.Append("null");
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }
}
