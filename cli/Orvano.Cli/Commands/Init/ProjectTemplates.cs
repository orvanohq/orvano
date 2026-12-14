using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Init;

/// <summary>One file of a template as embedded: its path in the template folder and its bytes.</summary>
internal sealed record TemplateFile(string Source, byte[] Bytes)
{
    /// <summary>Whether placeholders are filled in (the name ends <c>.tmpl</c>).</summary>
    public bool IsTemplate => Source.EndsWith(".tmpl", StringComparison.Ordinal);

    /// <summary>
    /// The path <c>init</c> writes: every segment that starts <c>dot_</c> starts with a <c>.</c> instead, and a <c>.tmpl</c>
    /// ending is dropped (spec 0079, AC-8).
    /// </summary>
    public string Target
    {
        get
        {
            var path = IsTemplate ? Source[..^".tmpl".Length] : Source;
            return string.Join('/', path.Split('/').Select(s => s.StartsWith("dot_", StringComparison.Ordinal) ? "." + s["dot_".Length..] : s));
        }
    }
}

/// <summary>A project template: <c>templates/&lt;name&gt;/</c> embedded in the binary, with its <c>template.json</c>.</summary>
internal sealed record ProjectTemplate(string Name, string Description, string Sdk, IReadOnlyList<string> NextSteps, IReadOnlyList<TemplateFile> Files);

/// <summary>The values a template's placeholders take (spec 0079, *Placeholders*).</summary>
internal sealed record TemplateValues(string OrvanoUrl, string ProjectId, string ProjectName, string PackageName, string DartPackage, string SdkVersion, string Template)
{
    /// <summary>The project ID a dry run writes when the project does not exist yet.</summary>
    public const string PendingProjectId = "prj_00000000000000000000000000";
}

/// <summary>
/// The templates <c>orvano init --template</c> writes (spec 0079): the files of <c>templates/next|flutter|dart/</c> and the
/// <c>AGENTS.md</c> block of <c>templates/agent/</c>, embedded under <c>project-templates/</c>.
/// </summary>
internal static partial class ProjectTemplates
{
    private const string Prefix = "project-templates/";

    /// <summary>The templates, in the order the help lists them.</summary>
    public static IReadOnlyList<string> Names { get; } = ["next", "flutter", "dart"];

    /// <summary>Every placeholder a <c>.tmpl</c> file may hold.</summary>
    public static IReadOnlyList<string> Placeholders { get; } =
        ["orvano_url", "project_id", "project_name", "package_name", "dart_package", "sdk_version", "template"];

    /// <summary>The template's own file, read by <c>init</c> and never written.</summary>
    public const string ManifestFile = "template.json";

    // A value goes into these files as code or data, so it may not hold a quote, a backslash, a dollar sign or a control character.
    private static readonly string[] CodeEndings = [".dart", ".ts", ".tsx", ".js", ".json", ".yaml", ".yml", ".env", ".local"];

    /// <summary>Every embedded file under <paramref name="folder"/> (<c>next</c>, <c>agent</c>, …), by path, in ordinal order.</summary>
    public static IReadOnlyList<TemplateFile> Files(string folder)
    {
        var assembly = typeof(ProjectTemplates).Assembly;
        var prefix = $"{Prefix}{folder}/";
        var files = new List<TemplateFile>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var normal = name.Replace('\\', '/');
            if (!normal.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files.Add(new TemplateFile(normal[prefix.Length..], copy.ToArray()));
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Source, b.Source));
        return files;
    }

    /// <summary>The template <paramref name="name"/>, its manifest read and its manifest left out of the files.</summary>
    public static ProjectTemplate Get(string name)
    {
        var all = Files(name);
        var manifest = all.Single(f => f.Source == ManifestFile);
        var json = JsonNode.Parse(manifest.Bytes)!.AsObject();
        return new ProjectTemplate(
            name,
            json["description"]!.GetValue<string>(),
            json["sdk"]!.GetValue<string>(),
            [.. json["next_steps"]!.AsArray().Select(n => n!.GetValue<string>())],
            [.. all.Where(f => f.Source != ManifestFile)]);
    }

    /// <summary>
    /// The <c>AGENTS.md</c> block (spec 0079, *AGENTS.md block*): <c>templates/agent/AGENTS.md.tmpl</c>, then, with a template,
    /// its <c>### Stack</c> part from <c>templates/agent/stack-&lt;name&gt;.md</c>. Lines end in <c>\n</c>.
    /// </summary>
    public static string AgentsBlock(string? template)
    {
        var files = Files("agent");
        string Text(string source) => Encoding.UTF8.GetString(files.Single(f => f.Source == source).Bytes).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        var block = Text("AGENTS.md.tmpl");
        return template is null ? block + "\n" : $"{block}\n\n{Text($"stack-{template}.md")}\n";
    }

    /// <summary>
    /// Fills every <c>{{name}}</c> of <paramref name="text"/> in one pass, left to right, so a value holding <c>{{</c> is
    /// never expanded again. <paramref name="target"/> picks the escaping: Markdown escapes the project name, and a code or
    /// data file refuses a value it could break out of.
    /// </summary>
    public static string Fill(string text, TemplateValues values, string target)
    {
        var markdown = target.EndsWith(".md", StringComparison.Ordinal);
        var code = !markdown && CodeEndings.Any(e => target.EndsWith(e, StringComparison.Ordinal));
        return Placeholder().Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            var value = name switch
            {
                "orvano_url" => values.OrvanoUrl,
                "project_id" => values.ProjectId,
                "project_name" => markdown ? EscapeMarkdown(values.ProjectName) : values.ProjectName,
                "package_name" => values.PackageName,
                "dart_package" => values.DartPackage,
                "sdk_version" => values.SdkVersion,
                "template" => values.Template,
                _ => throw new InvalidOperationException($"{target} holds the unknown placeholder {{{{{name}}}}}."),
            };
            if (code && !SafeInCode(value))
            {
                throw CliErrors.InputInvalid(
                    $"The {name.Replace('_', ' ')} cannot go into {target}: it holds a quote, a backslash, a dollar sign or a control character.",
                    "Pick a project with a plain name, or another folder name.");
            }

            return value;
        });
    }

    /// <summary>Whether a value may go into a code or data file as it is.</summary>
    public static bool SafeInCode(string value) => value.All(c => c is not ('"' or '\'' or '\\' or '$' or '`') && !char.IsControl(c));

    /// <summary>The project name as Markdown text: every character Markdown gives a meaning escaped by a backslash.</summary>
    public static string EscapeMarkdown(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                builder.Append(' ');
                continue;
            }

            if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#' or '|')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>The npm <c>name</c> for a folder (spec 0079, *Names*).</summary>
    public static string PackageName(string folderName)
    {
        var lower = NotNpm().Replace(folderName.ToLowerInvariant(), "-").TrimStart('.', '_', '-');
        if (lower.Length > 214)
        {
            lower = lower[..214];
        }

        lower = lower.TrimEnd('-');
        return lower.Length == 0 ? "orvano-app" : lower;
    }

    /// <summary>The pubspec <c>name</c> for a folder (spec 0079, *Names*).</summary>
    public static string DartPackage(string folderName)
    {
        var name = NotDart().Replace(folderName.ToLowerInvariant(), "_").Trim('_');
        if (name.Length == 0)
        {
            return "orvano_app";
        }

        return char.IsAsciiDigit(name[0]) || DartWords.Contains(name) ? "app_" + name : name;
    }

    // The Dart language's reserved words, built in identifiers and contextual keywords.
    private static readonly HashSet<string> DartWords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "assert", "async", "await", "base", "break", "case", "catch", "class", "const", "continue", "covariant",
        "default", "deferred", "do", "dynamic", "else", "enum", "export", "extends", "extension", "external", "factory", "false",
        "final", "finally", "for", "function", "get", "hide", "if", "implements", "import", "in", "interface", "is", "late",
        "library", "mixin", "new", "null", "of", "on", "operator", "part", "required", "rethrow", "return", "sealed", "set", "show",
        "static", "super", "switch", "sync", "this", "throw", "true", "try", "type", "typedef", "var", "void", "when", "while",
        "with", "yield",
    };

    [GeneratedRegex(@"\{\{([a-z_]+)\}\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex NotNpm();

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex NotDart();
}
