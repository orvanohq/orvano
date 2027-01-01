using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Mcp;

/// <summary>What a resource URI names (spec 0069, "Resource table").</summary>
public enum McpResourceKind
{
    /// <summary><c>orvano://project/config</c>.</summary>
    Config,

    /// <summary><c>orvano://databases</c>, the project's databases (spec 0094, AC-22).</summary>
    Databases,

    /// <summary><c>orvano://databases/&lt;database&gt;/schema</c>, one database's schema (spec 0094, AC-22).</summary>
    DatabaseSchema,

    /// <summary><c>orvano://events</c>.</summary>
    Events,

    /// <summary><c>orvano://docs/&lt;slug&gt;</c>.</summary>
    Doc,

    /// <summary><c>orvano://skills/&lt;name&gt;</c> (spec 0078).</summary>
    Skill,
}

/// <summary>One entry of <c>resources/list</c>.</summary>
/// <param name="Uri">The resource URI.</param>
/// <param name="Name">Its short name.</param>
/// <param name="Title">Its title for people.</param>
/// <param name="Description">What it holds, written for a model.</param>
/// <param name="MimeType">Its content type.</param>
public sealed record McpResourceEntry(string Uri, string Name, string Title, string Description, string MimeType);

/// <summary>
/// A parsed resource URI (spec 0069, AC-6, AC-7): the kind, and for a docs page its slug as decoded (which may still
/// break the slug grammar; the reader answers that as a missing page).
/// </summary>
/// <param name="Kind">What the URI names.</param>
/// <param name="Slug">The docs slug, the skill name (spec 0078) or the database name (spec 0094), or null.</param>
public readonly record struct McpResourceUri(McpResourceKind Kind, string? Slug)
{
    /// <summary>
    /// Parses <paramref name="uri"/>: at most <see cref="McpResources.MaxUriLength"/> characters, a fragment dropped, no
    /// query, the exact lowercase prefixes, and a docs slug percent decoded once (a malformed escape refuses).
    /// </summary>
    public static bool TryParse(string? uri, out McpResourceUri parsed)
    {
        parsed = default;
        if (uri is null || uri.Length == 0 || uri.Length > McpResources.MaxUriLength)
        {
            return false;
        }

        var hash = uri.IndexOf('#', StringComparison.Ordinal);
        var text = hash >= 0 ? uri[..hash] : uri;
        if (text.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        switch (text)
        {
            case McpResources.ConfigUri:
                parsed = new McpResourceUri(McpResourceKind.Config, null);
                return true;
            case McpResources.DatabasesUri:
                parsed = new McpResourceUri(McpResourceKind.Databases, null);
                return true;
            case McpResources.EventsUri:
                parsed = new McpResourceUri(McpResourceKind.Events, null);
                return true;
        }

        // A database's schema: one segment between the prefix and /schema. The reader checks the name's grammar, so a bad
        // name answers the same not found as a database the project lacks.
        // The length comes first: without a name, the prefix and the suffix share their slash.
        if (text.Length > McpResources.DatabasesPrefix.Length + McpResources.SchemaSuffix.Length
            && text.StartsWith(McpResources.DatabasesPrefix, StringComparison.Ordinal) && text.EndsWith(McpResources.SchemaSuffix, StringComparison.Ordinal))
        {
            var name = text[McpResources.DatabasesPrefix.Length..^McpResources.SchemaSuffix.Length];
            if (name.Contains('/', StringComparison.Ordinal))
            {
                return false;
            }

            parsed = new McpResourceUri(McpResourceKind.DatabaseSchema, name);
            return true;
        }

        var (kind, prefix) = text.StartsWith(McpResources.DocsPrefix, StringComparison.Ordinal) ? (McpResourceKind.Doc, McpResources.DocsPrefix)
            : text.StartsWith(McpResources.SkillsPrefix, StringComparison.Ordinal) ? (McpResourceKind.Skill, McpResources.SkillsPrefix)
            : (McpResourceKind.Config, null);
        if (prefix is null)
        {
            return false;
        }

        var rest = text[prefix.Length..];
        if (rest.Length == 0 || !TryDecode(rest, out var slug) || slug.Length == 0)
        {
            return false;
        }

        parsed = new McpResourceUri(kind, slug);
        return true;
    }

    // Percent decodes once: every % must start a pair of hex digits, and the bytes must be UTF-8.
    private static bool TryDecode(string text, out string decoded)
    {
        decoded = "";
        if (!text.Contains('%', StringComparison.Ordinal))
        {
            decoded = text;
            return true;
        }

        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !IsHex(text[i + 1]) || !IsHex(text[i + 2]))
                {
                    return false;
                }

                bytes.Add((byte)((HexValue(text[i + 1]) << 4) | HexValue(text[i + 2])));
                i += 2;
                continue;
            }

            if (c > 0x7F)
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                continue;
            }

            bytes.Add((byte)c);
        }

        try
        {
            decoded = new UTF8Encoding(false, true).GetString([.. bytes]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
}

/// <summary>
/// The MCP resources (spec 0069): the fixed entries, the docs template, the URI rules and the slug grammar. Pure, so the
/// CLI's local MCP server (feature 78) serves the same resources.
/// </summary>
public static partial class McpResources
{
    /// <summary>The project configuration snapshot.</summary>
    public const string ConfigUri = "orvano://project/config";

    /// <summary>The project's databases (spec 0094, AC-22).</summary>
    public const string DatabasesUri = "orvano://databases";

    /// <summary>The prefix of a database's schema.</summary>
    public const string DatabasesPrefix = "orvano://databases/";

    /// <summary>The end of a database's schema URI.</summary>
    public const string SchemaSuffix = "/schema";

    /// <summary>The database schema template.</summary>
    public const string DatabaseSchemaTemplate = "orvano://databases/{database}/schema";

    /// <summary>The database schema template's title.</summary>
    public const string DatabaseSchemaTemplateTitle = "Database schema";

    /// <summary>The database schema template's description.</summary>
    public const string DatabaseSchemaTemplateDescription =
        "One database's tables with their columns, indexes and permission rules, as describe_schema answers. Read orvano://databases for the names; every project has default.";

    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string DatabaseNameText = "^[a-z][a-z0-9_]{0,31}";

    /// <summary>A database name as the API takes it (spec 0094, AC-2).</summary>
    public const string DatabaseNamePattern = DatabaseNameText + "$";

    /// <summary>The deliverable event catalog.</summary>
    public const string EventsUri = "orvano://events";

    /// <summary>The prefix of a docs page.</summary>
    public const string DocsPrefix = "orvano://docs/";

    /// <summary>The docs page template.</summary>
    public const string DocsTemplate = "orvano://docs/{slug}";

    /// <summary>The prefix of a skill (spec 0078).</summary>
    public const string SkillsPrefix = Skills.SkillNames.UriPrefix;

    /// <summary>The skill template (spec 0078, AC-21).</summary>
    public const string SkillsTemplate = "orvano://skills/{name}";

    /// <summary>The skill template's title.</summary>
    public const string SkillsTemplateTitle = "Orvano skill";

    /// <summary>The skill template's description.</summary>
    public const string SkillsTemplateDescription =
        "One Orvano skill as Markdown: when to use it, the SDK calls, common mistakes and a checklist. The names are in get_skill's description.";

    /// <summary>The longest URI a read takes.</summary>
    public const int MaxUriLength = 512;

    /// <summary>The most docs entries <c>resources/list</c> answers.</summary>
    public const int MaxDocEntries = 500;

    /// <summary>The JSON content type.</summary>
    public const string Json = "application/json";

    /// <summary>The Markdown content type.</summary>
    public const string Markdown = "text/markdown";

    /// <summary>The longest docs slug.</summary>
    public const int MaxSlugLength = 100;

    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string SlugText = "^[a-z0-9][a-z0-9-]*(/[a-z0-9][a-z0-9-]*)*";

    /// <summary>The docs slug grammar: lowercase words joined by <c>-</c>, in parts joined by <c>/</c>.</summary>
    public const string SlugPattern = SlugText + "$";

    /// <summary>The config resource entry.</summary>
    public static readonly McpResourceEntry Config = new(ConfigUri, "config", "Project configuration",
        "What this project has set up, in orvano.json's format: auth settings, platforms, buckets, room rules, email topics and templates, functions with their triggers, secret names and webhooks. A read only snapshot; sections your token cannot read are listed under omitted.",
        Json);

    /// <summary>The databases resource entry.</summary>
    public static readonly McpResourceEntry Databases = new(DatabasesUri, "databases", "Databases",
        "The project's databases (default first) with their type and table count, as list_databases answers. Read orvano://databases/<name>/schema for one database's tables.", Json);

    /// <summary>The schema URI of the database <paramref name="name"/>.</summary>
    public static string DatabaseSchemaUri(string name) => DatabasesPrefix + name + SchemaSuffix;

    /// <summary>Whether <paramref name="name"/> follows the database name grammar.</summary>
    public static bool IsDatabaseName(string? name) => name is { Length: > 0 and <= 32 } && DatabaseName().IsMatch(name);

    /// <summary>The message of a database the project does not have (spec 0094, AC-22); the name is shown only when valid.</summary>
    public static string MissingDatabaseMessage(string? name) =>
        $"No database {(IsDatabaseName(name) ? name : "with that name")}. Read orvano://databases for the names.";

    /// <summary>The events resource entry.</summary>
    public static readonly McpResourceEntry Events = new(EventsUri, "events", "Events your app can receive",
        "The event types a webhook, a function trigger or a realtime subscription can receive, with each payload's schema.", Json);

    /// <summary>The docs template's description.</summary>
    public const string DocsTemplateDescription = "One page of the Orvano docs as Markdown. Find slugs with search_docs.";

    /// <summary>The docs template's title.</summary>
    public const string DocsTemplateTitle = "Orvano docs page";

    /// <summary>The scope a token needs to see and read the databases and schema resources.</summary>
    public const string SchemaScope = "database.read";

    /// <summary>The message of a URI no resource has (AC-7).</summary>
    public const string UnknownMessage = "Unknown resource. Call resources/list for the resources this server offers.";

    /// <summary>The message of a list of databases too large for one read (AC-3).</summary>
    public const string DatabasesTooLargeMessage = "The list of databases is too large for one resource read. Call list_databases to read it in pages.";

    /// <summary>The message of a schema too large for one read (AC-3).</summary>
    public const string SchemaTooLargeMessage = "The schema is too large for one resource read. Its migration files hold the same tables: run orvano db pull to write them.";

    /// <summary>The entry of the docs page with <paramref name="slug"/>.</summary>
    public static McpResourceEntry Doc(string slug, string title, string description) =>
        new(DocsPrefix + slug, slug, title, description, Markdown);

    /// <summary>The entry of the skill <paramref name="name"/> (spec 0078, AC-21).</summary>
    public static McpResourceEntry Skill(string name, string description) =>
        new(SkillsPrefix + name, name, "Orvano skill " + name, description, Markdown);

    /// <summary>The message of a skill that does not exist (AC-21); the name is shown only when it follows the grammar.</summary>
    public static string MissingSkillMessage(string? name) =>
        $"No skill {(Skills.SkillNames.IsValid(name) ? name : "with that name")}. Call get_skill's description or resources/list for the names.";

    /// <summary>Whether <paramref name="slug"/> follows the slug grammar and length.</summary>
    public static bool IsSlug(string? slug) => slug is { Length: > 0 and <= MaxSlugLength } && Slug().IsMatch(slug);

    /// <summary>The message of a docs page that does not exist (AC-6); the slug is shown only when it is a valid slug.</summary>
    public static string MissingDocMessage(string? slug) =>
        $"No docs page {(IsSlug(slug) ? slug : "that slug")}. Call search_docs to find one.";

    /// <summary>The fixed entries <c>resources/list</c> answers first, for a token with <paramref name="scopes"/> (AC-2).</summary>
    public static IReadOnlyList<McpResourceEntry> Fixed(IReadOnlyCollection<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        return scopes.Contains(SchemaScope) ? [Config, Databases, Events] : [Config, Events];
    }

    [GeneratedRegex(DatabaseNameText + "\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(SlugText + "\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();
}

/// <summary>The events resource (spec 0069, AC-5): the deliverable part of the event catalog.</summary>
public static class McpEvents
{
    /// <summary>How an app receives these events.</summary>
    public const string Receive =
        "Webhooks (create_webhook) and function triggers (create_function_trigger) take these types as event patterns, such as db.row.* or storage.file.created. "
        + "The realtime SDK clients deliver the db.row.* and storage.file.* events of a table or bucket the user may read on the channels db.<database>.<table> and storage.<bucket>.";

    private static readonly string[] Fields = ["type", "summary", "description", "resource", "payload"];

    /// <summary>
    /// The resource from the <c>contract.get_events</c> body: its envelope, the entries whose type is exactly one of
    /// <paramref name="deliverable"/> in catalog order with their fields unchanged, and <see cref="Receive"/>.
    /// </summary>
    public static JsonObject Build(JsonObject catalog, IReadOnlySet<string> deliverable)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(deliverable);
        var events = new JsonArray();
        foreach (var entry in (catalog["events"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (entry["type"] is JsonValue type && type.TryGetValue(out string? name) && deliverable.Contains(name))
            {
                events.Add((JsonNode)McpConfigShapes.Pick(entry, Fields));
            }
        }

        return new JsonObject
        {
            ["envelope"] = catalog["envelope"]?.DeepClone(),
            ["events"] = events,
            ["receive"] = Receive,
        };
    }
}

/// <summary>One read of the config resource's plan (spec 0075, AC-27).</summary>
/// <param name="Name">The section: <c>project</c> or one of <see cref="Config.ConfigSections.All"/>.</param>
/// <param name="Operation">The operation it reads.</param>
/// <param name="Path">The request path, with its query.</param>
/// <param name="Scope">The scope an agent token needs, or null.</param>
/// <param name="Required">The read must answer, or the whole resource fails.</param>
public sealed record McpConfigSection(string Name, string Operation, string Path, string? Scope, bool Required);

/// <summary>What one config read answered.</summary>
/// <param name="Section">The section.</param>
/// <param name="Body">The <c>200</c> body (a list's first page, its entries completed by their own reads), or null.</param>
/// <param name="Code">The problem code when it did not answer <c>200</c>, <c>too_large</c> when over the cap, or null.</param>
public sealed record McpConfigRead(McpConfigSection Section, JsonObject? Body, string? Code);

/// <summary>The cuts the config and events resources share (spec 0069).</summary>
public static class McpConfigShapes
{
    /// <summary>
    /// A URL cut to its origin (spec 0069): its path, query and fragment become <c>/…</c>, its user info is dropped, so a
    /// token in the path or query never shows. Text that is not an absolute URL is answered as <c>[redacted]</c>.
    /// </summary>
    public static string OriginOf(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Host.Length == 0)
        {
            return McpRedaction.Redacted;
        }

        var origin = parsed.IsDefaultPort ? $"{parsed.Scheme}://{parsed.Host}" : $"{parsed.Scheme}://{parsed.Host}:{parsed.Port}";
        var rest = parsed.PathAndQuery + parsed.Fragment;
        return rest is "" or "/" ? origin : origin + "/…";
    }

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
}
