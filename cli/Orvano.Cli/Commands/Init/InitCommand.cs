using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Config;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Init;

/// <summary>
/// <c>orvano init [&lt;folder&gt;] [--new-project &lt;name&gt;] [--template next|flutter|dart] [--agent] [--editor &lt;name&gt;]...
/// [--mcp local|remote] [--force]</c> (spec 0079): links a folder to a project, writes <c>orvano.json</c>, starts from an
/// embedded template and sets a coding agent up. Every file is planned before anything is created or written (AC-21).
/// </summary>
internal static class InitCommand
{
    private static readonly Argument<string?> Folder = new("folder")
    {
        Description = "The folder to set up, created when missing. Default: the working folder.",
        Arity = ArgumentArity.ZeroOrOne,
    };

    private static readonly Option<string?> NewProject = new("--new-project") { Description = "Create a project with this name and link the folder to it." };

    private static readonly Option<string?> Template = new("--template") { Description = "Start from a template: next, flutter or dart." };

    private static readonly Option<bool> Agent = new("--agent")
    {
        Description = "Set a coding agent up: MCP settings for your editor, an Orvano block in AGENTS.md, and the skills.",
    };

    private static readonly Option<string[]> Editor = new("--editor")
    {
        Description = "With --agent: the editor to write MCP settings for: claude, codex, cursor, copilot or gemini. Repeat it or use a comma list. Default: the editors found in the folder.",
        AllowMultipleArgumentsPerToken = false,
    };

    private static readonly Option<string?> Mcp = new("--mcp")
    {
        Description = "With --agent: local (default) starts orvano mcp with your CLI login; remote points the editor at <instance>/mcp, where it signs in with OAuth.",
    };

    private static readonly Option<bool> Force = new("--force")
    {
        Description = "Replace files init would otherwise leave alone: a conflicting template file, a link to another project, orvano.json, an edited Orvano block or MCP entry.",
    };

    private const string LinkPath = ".orvano/link.json";
    private const string LinkIgnorePath = ".orvano/.gitignore";
    private const string ConfigPath = "orvano.json";
    private const string GitIgnorePath = ".gitignore";

    public static Command Create(CliHost host)
    {
        var command = new Command("init", "Link a folder to a project and write orvano.json. Optionally start from a template (--template) and set a coding agent up (--agent).")
        {
            Folder, NewProject, Template, Agent, Editor, Mcp, Force,
        };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private sealed record Flags(string Root, string? NewProject, string? Template, bool Agent, IReadOnlyList<string>? Editors, bool Remote, bool Force);

    /// <summary>The project <c>init</c> works for: known (<see cref="Id"/> set) or still to create (<see cref="Id"/> null).</summary>
    private sealed class Target(string? id, string name, bool picked)
    {
        public string? Id { get; set; } = id;

        public string Name { get; set; } = name;

        /// <summary>A create the picker asked for, so a refused name is asked again (AC-4).</summary>
        public bool Picked { get; } = picked;

        public bool Created { get; set; }
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        // (1) The flags (AC-1).
        var flags = ReadFlags(context, parse);

        // (2) The root, the instance, the credential and the project choice, with no create (AC-2 to AC-4).
        var root = new ProjectRoot(flags.Root);
        context.UseRoot(root);
        var notices = new List<string>();
        if (ParentRoot(flags.Root) is { } parent)
        {
            notices.Add($"{parent} is already an Orvano project folder. This folder becomes a separate one; commands run inside it use its own link and orvano.json.");
        }

        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var target = await ChooseAsync(context, api, instance, credential, flags, cancellationToken).ConfigureAwait(false);

        // (3) Every local plan, so a conflict stops the run before anything is created (AC-21).
        var files = new List<PlannedFile>();
        var conflicts = new List<string>();
        var link = PlanLink(context, flags, instance, target);
        files.Add(link);
        var config = PlanConfig(flags);
        files.Add(config);
        var template = flags.Template is null ? null : ProjectTemplates.Get(flags.Template);
        var templateFiles = template is null ? [] : PlanTemplate(flags, instance, target, context.Host.Version, template, conflicts);
        files.AddRange(templateFiles);
        if (conflicts.Count > 0)
        {
            throw CliErrors.TemplateConflicts(conflicts);
        }

        IReadOnlyList<string>? editors = null;
        var agentFiles = new List<PlannedFile>();
        if (flags.Agent)
        {
            editors = flags.Editors ?? InitSkills.Detect(flags.Root);
            if (editors.Count == 0)
            {
                notices.Add("No editor found in this folder. Pass --editor claude, codex, cursor, copilot or gemini to write its MCP settings.");
            }

            agentFiles.AddRange(PlanAgent(context, flags, instance, editors, notices));
            files.AddRange(agentFiles);
        }

        // (4) The create, then at once the link (AC-4, AC-5). The folder is made here, never in a dry run.
        if (!context.DryRun)
        {
            Directory.CreateDirectory(flags.Root);
            if (target.Id is null)
            {
                await CreateAsync(context, api, target, cancellationToken).ConfigureAwait(false);
                link.Content = LinkBytes(new LinkFile(1, instance.Url, target.Id!, target.Name));

                // The template was rendered with a stand in ID; render it again with the new project's.
                if (template is not null)
                {
                    var rendered = PlanTemplate(flags, instance, target, context.Host.Version, template, conflicts).ToDictionary(f => f.Path, StringComparer.Ordinal);
                    foreach (var file in templateFiles)
                    {
                        file.Content = rendered[file.Path].Content;
                    }
                }
            }

            WriteLink(flags.Root, link);
        }

        try
        {
            // (5) The config reads (AC-6), and (6) the writes in their order (AC-21).
            JsonNode? configFields = null;
            PulledConfig? pulled = null;
            if (config.Action is FileAction.Create or FileAction.Replace)
            {
                if (target.Id is null)
                {
                    config.Note = "the new project's setup";
                }
                else
                {
                    var project = new ProjectRef(target.Id, target.Name);
                    var migrations = MigrationFiles.Read(root.MigrationsFolder);
                    pulled = await ConfigPull.ReadAsync(context, api, project, credential.IsAgent, migrations, cancellationToken).ConfigureAwait(false);
                    config.Content = FilePlan.Utf8(pulled.Text);
                    configFields = pulled.Fields();
                }
            }

            JsonNode? skills = null;
            var skillLines = new List<string>();
            CliException? skillFailure = null;
            if (!context.DryRun)
            {
                FilePlan.Write(flags.Root, config);
                foreach (var file in templateFiles.Where(f => f.Path != GitIgnorePath))
                {
                    FilePlan.Write(flags.Root, file);
                }

                foreach (var file in templateFiles.Where(f => f.Path == GitIgnorePath))
                {
                    FilePlan.Write(flags.Root, file);
                }

                foreach (var file in agentFiles)
                {
                    FilePlan.Write(flags.Root, file);
                }
            }

            if (flags.Agent)
            {
                var (result, lines, failure) = InitSkills.Install(flags.Root, editors!, flags.Force, context.DryRun, context.Host.Version);
                skills = result;
                skillLines.AddRange(lines);
                skillFailure = failure;
            }

            Report(context, flags, instance, target, template, editors, files, configFields, pulled, skills, skillLines, notices);
            if (skillFailure is not null)
            {
                // AC-18: a skill the installer could not write ends init with its error, after the files already written.
                throw skillFailure;
            }
        }
        catch (CliException e) when (target.Created)
        {
            throw e.As(e.Code, $"{e.Detail} The project {target.Name} ({target.Id}) was created and this folder linked to it; run the same orvano init again to finish.",
                e.Hint, e.ExitCode);
        }
    }

    // ---- (1) Flags (AC-1) ---------------------------------------------------------------------------------------

    private static Flags ReadFlags(CliContext context, ParseResult parse)
    {
        var template = parse.GetValue(Template);
        if (template is not null && !ProjectTemplates.Names.Contains(template))
        {
            throw CliErrors.Usage($"{template} is not a template. Use next, flutter or dart.", "Pass --template next, --template flutter or --template dart.");
        }

        var agent = parse.GetValue(Agent);
        var editorValues = parse.GetValue(Editor) ?? [];
        var mcp = parse.GetValue(Mcp);
        if (!agent && (editorValues.Length > 0 || mcp is not null))
        {
            throw CliErrors.Usage($"{(editorValues.Length > 0 ? "--editor" : "--mcp")} works only with --agent.", "Add --agent.");
        }

        if (mcp is not null && mcp is not ("local" or "remote"))
        {
            throw CliErrors.Usage($"{mcp} is not an MCP mode. Use local or remote.", "Pass --mcp local or --mcp remote.");
        }

        List<string>? editors = null;
        if (editorValues.Length > 0)
        {
            editors = [];
            foreach (var value in editorValues.SelectMany(v => v.Split(',')).Select(v => v.Trim()).Where(v => v.Length > 0))
            {
                if (AgentEditor.Find(value) is null)
                {
                    throw CliErrors.Usage($"{value} is not an editor init knows. Use claude, codex, cursor, copilot or gemini.", "Pass --editor with one of those names.");
                }

                if (!editors.Contains(value))
                {
                    editors.Add(value);
                }
            }

            // Write them in the table's order, so the result does not depend on how the flags were typed.
            editors = [.. AgentEditor.All.Select(e => e.Name).Where(editors.Contains)];
        }

        var newProject = parse.GetValue(NewProject);
        if (newProject is not null && context.ProjectFlag is { Length: > 0 })
        {
            throw CliErrors.Usage("Pass --project or --new-project, not both.", "Keep --project to link an existing project, or --new-project to create one.");
        }

        if (newProject is not null && newProject.Trim().Length == 0)
        {
            throw CliErrors.Usage("--new-project needs a name.", "Pass --new-project <name>.");
        }

        var folder = parse.GetValue(Folder);
        var full = Path.GetFullPath(folder is { Length: > 0 } ? folder : ".", context.Host.WorkingDirectory);
        if (File.Exists(full))
        {
            throw CliErrors.Usage($"{full} is a file, not a folder.", "Pass a folder, or leave the argument out to use the working folder.");
        }

        return new Flags(Path.TrimEndingDirectorySeparator(full), newProject?.Trim(), template, agent, editors, mcp == "remote", parse.GetValue(Force));
    }

    // ---- (2) Root and project (AC-2, AC-4) ------------------------------------------------------------------------

    /// <summary>The nearest folder above <paramref name="root"/> that is a project root, or <see langword="null"/>.</summary>
    private static string? ParentRoot(string root)
    {
        for (var dir = new DirectoryInfo(root).Parent; dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".orvano")) || Directory.Exists(Path.Combine(dir.FullName, "orvano"))
                || File.Exists(Path.Combine(dir.FullName, "orvano.json")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    private static async Task<Target> ChooseAsync(CliContext context, ApiClient api, Instance instance, Credential credential, Flags flags, CancellationToken cancellationToken)
    {
        var given = context.ProjectFlag is { Length: > 0 } flag ? flag : context.Env("ORVANO_PROJECT");
        var link = context.Link is { } own && CliContext.SameUrl(own.Url, instance.Url) ? own : null;
        if (credential.IsAgent)
        {
            if (flags.NewProject is not null)
            {
                throw CliErrors.CreateNeedsPerson();
            }

            // Spec 0033, AC-23: an agent token works in its own project and refuses any other one named.
            var current = await CliContext.CurrentAgentAsync(api, cancellationToken).ConfigureAwait(false);
            if (given is not null && given != current.Project.Id && given != current.Project.Name)
            {
                throw CliErrors.ProjectMismatch(given, current.Project.Id);
            }

            return new Target(current.Project.Id, current.Project.Name, false);
        }

        if (flags.NewProject is { } name)
        {
            // A rerun after a failure finds the project it made through the link, so it never makes a second one.
            if (link is not null && link.ProjectName == name)
            {
                var projects = await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false);
                if (projects.FirstOrDefault(p => p.Id == link.ProjectId && p.Name == name) is { } same)
                {
                    return new Target(same.Id, same.Name, false);
                }
            }

            return new Target(null, name, false);
        }

        if (given is not null)
        {
            var projects = await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false);
            if (given.StartsWith("prj_", StringComparison.Ordinal))
            {
                return projects.FirstOrDefault(p => p.Id == given) is { } byId ? new Target(byId.Id, byId.Name, false) : throw CliErrors.ProjectNotFound(given);
            }

            var found = CliContext.FindByName(projects, given);
            return new Target(found.Id, found.Name ?? given, false);
        }

        if (link is not null)
        {
            var projects = await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false);
            return projects.FirstOrDefault(p => p.Id == link.ProjectId) is { } linked
                ? new Target(linked.Id, linked.Name, false)
                : throw CliErrors.LinkedProjectGone($"{link.ProjectName} ({link.ProjectId})");
        }

        if (!context.Interactive)
        {
            throw CliErrors.InputRequired("Which project? Nobody is here to pick one or name a new one.", "--project <name or id>, or --new-project <name>");
        }

        var all = await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false);
        var lines = all.Select((p, i) => $"  {i + 1}. {p.Name} ({p.Id})").Append($"  {all.Count + 1}. Create a new project");
        var answer = context.Ask($"Pick a project:\n{string.Join('\n', lines)}\nNumber: ")?.Trim();
        if (!int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || number > all.Count + 1)
        {
            throw CliErrors.Usage($"{answer} is not one of the numbers shown.", "Run orvano init again, or pass --project or --new-project.");
        }

        if (number <= all.Count)
        {
            return new Target(all[number - 1].Id, all[number - 1].Name, false);
        }

        return new Target(null, AskName(context, DefaultName(flags.Root)), true);
    }

    private static string DefaultName(string root)
    {
        var name = Path.GetFileName(root);
        return name.Length > 64 ? name[..64] : name.Length == 0 ? "my-app" : name;
    }

    private static string AskName(CliContext context, string fallback)
    {
        var answer = context.Ask($"Project name [{fallback}]: ")?.Trim();
        return answer is { Length: > 0 } ? answer : fallback;
    }

    // ---- (3) Plans (AC-5, AC-7, AC-9, AC-9a, AC-13 to AC-17, AC-20) -------------------------------------------------

    private static PlannedFile PlanLink(CliContext context, Flags flags, Instance instance, Target target)
    {
        FilePlan.CheckFolders(flags.Root, LinkPath);
        var look = FilePlan.Look(FilePlan.FullPath(flags.Root, LinkPath));
        var content = target.Id is null ? null : LinkBytes(new LinkFile(1, instance.Url, target.Id, target.Name));
        if (!look.Exists)
        {
            return new PlannedFile(LinkPath, FileAction.Create, content);
        }

        if (!look.IsFile)
        {
            return flags.Force && look.Link
                ? new PlannedFile(LinkPath, FileAction.Replace, content)
                : throw CliErrors.TemplateConflicts([LinkPath]);
        }

        var existing = context.Link!;
        if (target.Id is not null && existing.ProjectId == target.Id && CliContext.SameUrl(existing.Url, instance.Url))
        {
            return look.Bytes!.AsSpan().SequenceEqual(content) && IgnoreHoldsAll(flags.Root)
                ? new PlannedFile(LinkPath, FileAction.Unchanged, null) { Before = look.Bytes }
                : new PlannedFile(LinkPath, FileAction.Update, content) { Before = look.Bytes };
        }

        return flags.Force
            ? new PlannedFile(LinkPath, FileAction.Replace, content) { Before = look.Bytes }
            : throw CliErrors.LinkedElsewhere(existing);
    }

    private static bool IgnoreHoldsAll(string root)
    {
        var look = FilePlan.Look(FilePlan.FullPath(root, LinkIgnorePath));
        return look.IsFile && look.Bytes!.AsSpan().SequenceEqual("*\n"u8);
    }

    /// <summary>The link file's bytes, exactly as <c>orvano link</c> writes them (<see cref="ProjectRoot.WriteLink"/>).</summary>
    private static byte[] LinkBytes(LinkFile link) =>
        FilePlan.Utf8(JsonSerializer.Serialize(link, ConfigStore.Indented(CliJsonContext.Default.LinkFile)) + "\n");

    private static void WriteLink(string root, PlannedFile link)
    {
        if (link.Action is FileAction.Unchanged)
        {
            return;
        }

        FilePlan.CheckFolders(root, LinkIgnorePath);
        var ignore = FilePlan.Look(FilePlan.FullPath(root, LinkIgnorePath));
        if (!(ignore.IsFile && ignore.Bytes!.AsSpan().SequenceEqual("*\n"u8)))
        {
            FilePlan.Write(root, new PlannedFile(LinkIgnorePath, ignore.Exists ? FileAction.Replace : FileAction.Create, "*\n"u8.ToArray()) { Before = ignore.Bytes });
        }

        FilePlan.Write(root, link);
    }

    private static PlannedFile PlanConfig(Flags flags)
    {
        FilePlan.CheckFolders(flags.Root, ConfigPath);
        FilePlan.CheckFolders(flags.Root, "orvano/migrations/x.json");
        var look = FilePlan.Look(FilePlan.FullPath(flags.Root, ConfigPath));
        if (!look.Exists)
        {
            return new PlannedFile(ConfigPath, FileAction.Create, null);
        }

        if (!look.IsFile && !look.Link)
        {
            throw CliErrors.TemplateConflicts([ConfigPath]);
        }

        if (!flags.Force)
        {
            return new PlannedFile(ConfigPath, FileAction.Kept, null) { Before = look.Bytes };
        }

        return new PlannedFile(ConfigPath, FileAction.Replace, null) { Before = look.Bytes };
    }

    private static List<PlannedFile> PlanTemplate(Flags flags, Instance instance, Target target, string version, ProjectTemplate template, List<string> conflicts)
    {
        var folderName = Path.GetFileName(flags.Root);
        var values = new TemplateValues(instance.Url, target.Id ?? TemplateValues.PendingProjectId, target.Name, ProjectTemplates.PackageName(folderName),
            ProjectTemplates.DartPackage(folderName), version, template.Name);
        FilePlan.CheckTemplatePaths(template.Files.Select(f => f.Target));
        var planned = new List<PlannedFile>();
        foreach (var file in template.Files.OrderBy(f => f.Target, StringComparer.Ordinal))
        {
            var path = file.Target;
            FilePlan.CheckFolders(flags.Root, path);
            var text = file.IsTemplate ? Encoding.UTF8.GetString(file.Bytes) : null;
            var bytes = text is null ? file.Bytes : FilePlan.Utf8(ProjectTemplates.Fill(text, values, path));
            var look = FilePlan.Look(FilePlan.FullPath(flags.Root, path));
            if (!look.Exists)
            {
                planned.Add(new PlannedFile(path, FileAction.Create, bytes));
                continue;
            }

            if (path == GitIgnorePath && look.IsFile)
            {
                planned.Add(MergeGitIgnore(look.Bytes!, bytes, template.Name));
                continue;
            }

            // Before the create, a file that names the project cannot hold what init will write.
            var pending = target.Id is null && text is not null && text.Contains("{{project_id}}", StringComparison.Ordinal);
            if (look.IsFile && !pending && look.Bytes!.AsSpan().SequenceEqual(bytes))
            {
                planned.Add(new PlannedFile(path, FileAction.Unchanged, null) { Before = look.Bytes });
                continue;
            }

            if (flags.Force && (look.IsFile || look.Link))
            {
                planned.Add(new PlannedFile(path, FileAction.Replace, bytes) { Before = look.Bytes });
                continue;
            }

            conflicts.Add(path);
        }

        return planned;
    }

    /// <summary>AC-9a: the template's <c>.gitignore</c> lines the file lacks, appended under one comment.</summary>
    public static PlannedFile MergeGitIgnore(byte[] existing, byte[] template, string templateName)
    {
        var text = Encoding.UTF8.GetString(existing);
        static IEnumerable<string> Lines(string value) =>
            value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
        var have = Lines(text).ToHashSet(StringComparer.Ordinal);
        var missing = Lines(Encoding.UTF8.GetString(template)).Where(l => !have.Contains(l)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count == 0)
        {
            return new PlannedFile(GitIgnorePath, FileAction.Unchanged, null) { Before = existing };
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var builder = new StringBuilder(text);
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            builder.Append(newline);
        }

        if (text.Length > 0)
        {
            builder.Append(newline);
        }

        builder.Append($"# Added by orvano init ({templateName})").Append(newline);
        foreach (var line in missing)
        {
            builder.Append(line).Append(newline);
        }

        return new PlannedFile(GitIgnorePath, FileAction.Update, FilePlan.Utf8(builder.ToString())) { Before = existing };
    }

    private static List<PlannedFile> PlanAgent(CliContext context, Flags flags, Instance instance, IReadOnlyList<string> editors, List<string> notices)
    {
        var planned = new List<PlannedFile>();
        FilePlan.CheckFolders(flags.Root, "AGENTS.md");
        planned.Add(AgentFiles.PlanAgentsMd(flags.Root, ProjectTemplates.AgentsBlock(flags.Template), flags.Force));
        if (editors.Contains("claude"))
        {
            planned.Add(AgentFiles.PlanClaudeMd(flags.Root, flags.Force, notices));
        }

        var remote = flags.Remote ? $"{instance.Url}/mcp" : null;
        foreach (var editor in AgentEditor.All.Where(e => editors.Contains(e.Name)))
        {
            planned.Add(editor.JsonKey is null
                ? AgentFiles.PlanToml(flags.Root, editor, AgentEditor.CodexTable(remote))
                : AgentFiles.PlanJson(flags.Root, editor, editor.Entry(remote), flags.Force, notices));
        }

        if (editors.Count > 0 && remote is not null && IsLocalHost(instance.Url))
        {
            notices.Add($"The settings name {remote}, which only this machine or network reaches.");
        }

        if (editors.Count > 0 && remote is null && PathNotice(context) is { } path)
        {
            notices.Add(path);
        }

        return planned;
    }

    /// <summary>Whether the instance's host is a loopback, private or link local address, or a local name.</summary>
    public static bool IsLocalHost(string url)
    {
        var host = new Uri(url).IdnHost.Trim('[', ']');
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            : (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
    }

    /// <summary>AC-19: the notice when the editor's <c>orvano mcp</c> would not be found on the <c>PATH</c>.</summary>
    private static string? PathNotice(CliContext context)
    {
        var folders = (context.Env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        const string Missing = "Your editor starts orvano mcp, but orvano is not on your PATH. Install the CLI (https://orvano.dev/docs/cli/quickstart/) or put the full path to orvano in the settings.";
        if (!OperatingSystem.IsWindows())
        {
            return folders.Any(f => File.Exists(Path.Combine(f, "orvano"))) ? null : Missing;
        }

        var endings = (context.Env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        var found = folders.SelectMany(f => endings.Select(e => Path.Combine(f, "orvano" + e.ToLowerInvariant()))).Where(File.Exists).ToList();
        if (found.Count == 0)
        {
            return Missing;
        }

        return found.All(f => f.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            ? "orvano is on your PATH only as orvano.cmd (the npm launcher). Some editors cannot start it directly: if the server does not start, use \"command\": \"cmd\", \"args\": [\"/c\", \"orvano\", \"mcp\"]."
            : null;
    }

    // ---- (4) Create (AC-4) -------------------------------------------------------------------------------------

    private static async Task CreateAsync(CliContext context, ApiClient api, Target target, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var created = await api.PostAsync("/v1/projects", new InitCreateProjectRequest(target.Name), CliJsonContext.Default.InitCreateProjectRequest,
                    CliJsonContext.Default.ProjectBody, new CallOptions(), cancellationToken).ConfigureAwait(false);
                target.Id = created.Id;
                target.Name = created.Name;
                target.Created = true;
                return;
            }
            catch (CliException e) when (target.Picked && attempt < 3 && e.Code is "project.name_taken" or "request.validation_failed")
            {
                context.Output.Prompt($"{e.Detail}\n");
                target.Name = AskName(context, target.Name);
            }
        }
    }

    // ---- Output (AC-22, AC-23) ------------------------------------------------------------------------------------

    private static void Report(CliContext context, Flags flags, Instance instance, Target target, ProjectTemplate? template, IReadOnlyList<string>? editors,
        List<PlannedFile> files, JsonNode? configFields, PulledConfig? pulled, JsonNode? skills, List<string> skillLines, List<string> notices)
    {
        var dryRun = context.DryRun;
        if (files.Any(f => f.Path == ConfigPath && f.Action == FileAction.Kept))
        {
            notices.Insert(0, "Kept orvano.json. Run orvano plan to compare it with the project, or orvano pull to replace it.");
        }

        var nextSteps = template?.NextSteps ?? [];
        var result = new JsonObject
        {
            ["dry_run"] = dryRun,
            ["url"] = instance.Url,
            ["root"] = flags.Root,
            ["project"] = new JsonObject { ["id"] = target.Id, ["name"] = target.Name, ["created"] = target.Created },
            ["template"] = flags.Template,
            ["editors"] = editors is null ? null : new JsonArray([.. editors.Select(e => (JsonNode)e)]),
            ["files"] = new JsonArray([.. files.Select(f => (JsonNode)FileJson(f, dryRun))]),
            ["config"] = configFields?.DeepClone(),
            ["skills"] = skills?.DeepClone(),
            ["notices"] = new JsonArray([.. notices.Concat(skillLines).Select(n => (JsonNode)n)]),
            ["next_steps"] = new JsonArray([.. nextSteps.Select(s => (JsonNode)s)]),
        };

        context.Output.Result(result, output =>
        {
            if (target.Created)
            {
                output.WriteLine($"Created the project {target.Name} ({target.Id}) on {instance.Url}.");
            }
            else if (target.Id is null)
            {
                output.WriteLine($"Would create the project {target.Name} on {instance.Url}.");
            }

            foreach (var file in files)
            {
                output.WriteLine(FileLine(file, dryRun));
                if (file.Action == FileAction.Skip && file.Manual is { } manual)
                {
                    foreach (var line in manual.TrimEnd('\n').Split('\n'))
                    {
                        output.WriteLine($"    {line}");
                    }
                }

                if (file.Path == ConfigPath && pulled is not null)
                {
                    pulled.Print(output);
                }
            }

            foreach (var line in skillLines.Concat(notices))
            {
                output.WriteLine(line);
            }

            if (nextSteps.Count > 0)
            {
                output.WriteLine("Next:");
                foreach (var step in nextSteps)
                {
                    output.WriteLine($"  {step}");
                }
            }

            if (dryRun)
            {
                output.WriteLine("Dry run: nothing was created or written.");
            }
        });
    }

    private static JsonObject FileJson(PlannedFile file, bool dryRun)
    {
        var json = new JsonObject { ["path"] = file.Path, ["action"] = file.Word(dryRun) };
        if (file.Action == FileAction.Skip)
        {
            json["reason"] = file.Reason;
        }

        if (file.Note is not null)
        {
            json["note"] = file.Note;
        }

        return json;
    }

    private static string FileLine(PlannedFile file, bool dryRun)
    {
        var verb = (file.Action, dryRun) switch
        {
            (FileAction.Create, false) => "Created",
            (FileAction.Update, false) => "Updated",
            (FileAction.Replace, false) => "Replaced",
            (FileAction.Create, true) => "Would create",
            (FileAction.Update, true) => "Would update",
            (FileAction.Replace, true) => "Would replace",
            (FileAction.Unchanged, _) => "Unchanged",
            (FileAction.Kept, _) => "Kept",
            _ => dryRun ? "Would skip" : "Skipped",
        };
        var note = file.Note is null ? "" : $" ({file.Note})";
        if (file.Action != FileAction.Skip)
        {
            return $"{verb} {file.Path}{note}";
        }

        var why = file.Reason switch
        {
            "exists" => file.Path.EndsWith(".toml", StringComparison.Ordinal)
                ? "it already has an orvano server, so check that it matches:"
                : "it already has another orvano entry. Pass --force to replace it, or change it by hand to:",
            "not_plain_json" => "it has comments or is not plain JSON, so add this entry by hand:",
            "not_plain_toml" => "it has a multiline string, so add this table by hand:",
            "link" => file.Manual is null ? "it is a link, so init leaves it alone." : "it is a link, so add this by hand:",
            "edited" => "its Orvano block was edited. Pass --force to replace it.",
            "markers_broken" => "its orvano:start and orvano:end lines are missing a pair, repeated or out of order. Fix them, then run init again.",
            "no_import" => "it does not import AGENTS.md.",
            _ => file.Reason ?? "",
        };
        return $"{verb} {file.Path}: {why}";
    }
}
