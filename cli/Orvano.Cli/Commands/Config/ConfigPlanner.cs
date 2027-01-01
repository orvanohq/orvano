using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>A worked out plan (spec 0075, AC-7 to AC-12), with the client that made it.</summary>
internal sealed class ConfigPlan : IDisposable
{
    public required ApiClient Api { get; init; }

    public required ProjectRef Project { get; init; }

    public required bool Agent { get; init; }

    public required ProjectState State { get; init; }

    public required DiffResult Diff { get; init; }

    public IReadOnlyList<ConfigChange> Changes => Diff.Changes;

    public required bool DatabaseManaged { get; init; }

    /// <summary>
    /// Each database's migration step (spec 0094, AC-23): <c>default</c>, then the others by name. Empty when
    /// <c>database</c> is not managed.
    /// </summary>
    public required IReadOnlyList<DatabaseMigrations> Migrations { get; init; }

    /// <summary>The pending files of every database, in the order the apply runs them.</summary>
    public IReadOnlyList<(DatabaseMigrations Database, FileState File)> Pending => [.. Migrations.SelectMany(m => m.Pending.Select(p => (m, p)))];

    /// <summary>The applied migrations no file holds, in every database.</summary>
    public IReadOnlyList<(DatabaseMigrations Database, MigrationBody Migration)> NotInFiles => [.. Migrations.SelectMany(m => m.NotInFiles.Select(n => (m, n)))];

    /// <summary>The refusal of each database's check, in database order.</summary>
    public IEnumerable<JsonObject> CheckRefusals => Migrations.Select(m => m.CheckRefused).OfType<JsonObject>();

    /// <summary>The names the pending files need confirmed (AC-14, AC-15).</summary>
    public IReadOnlyList<string> MigrationConfirm { get; set; } = [];

    /// <summary>Names a file's own plan asks for that name a table an earlier file of this run creates (AC-15).</summary>
    public IReadOnlySet<string> AutoConfirmed { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    public string Digest { get; set; } = "";

    public bool HasWork => Changes.Count > 0 || Migrations.Any(m => m.Pending.Count > 0);

    /// <summary>Whether a run changes anything itself, so it needs a yes (spec 0104, AC-3): not when all of it is left for a person.</summary>
    public bool NeedsYes => Pending.Count > 0 || Changes.Any(c => c.Who != Who.Person);

    /// <summary>The tables the pending files create that no app user can see, as the text names them (spec 0104, AC-7).</summary>
    public IReadOnlyList<string> ClosedNames => [.. Migrations.SelectMany(m => m.ClosedTables.Select(m.Named))];

    public IEnumerable<ConfigChange> Refused => Changes.Where(c => c.Refused is not null);

    /// <summary>Every name the run needs confirmed: deletes the caller sends and the migrations' drops.</summary>
    public IReadOnlyList<string> ConfirmNames => [.. Changes.Where(c => c.Confirm is not null && c.Who != Who.Person).Select(c => c.Confirm!)
        .Concat(MigrationConfirm).Distinct(StringComparer.Ordinal)];

    public void Dispose() => Api.Dispose();

    /// <summary>The plan document (*Plan document*).</summary>
    public JsonObject ToDocument(bool dryRun)
    {
        var checks = Migrations.Where(m => m.Check is { Checked: true }).ToList();
        var migrations = new JsonObject
        {
            ["managed"] = DatabaseManaged,
            ["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)new JsonObject
            {
                ["database"] = p.Database.Database,
                ["file"] = p.File.File.File,
                ["operations"] = p.File.File.Operations.Count,
                ["changes"] = new JsonArray([.. p.Database.ChangesOf(p.File).Select(c => (JsonNode)new JsonObject { ["sign"] = c.Sign, ["text"] = c.Text })]),
                ["sha256"] = p.File.File.Sha256,
            })]),
            ["not_in_files"] = new JsonArray([.. NotInFiles.Select(n => (JsonNode)new JsonObject
            {
                ["database"] = n.Database.Database,
                ["id"] = n.Migration.Id,
                ["description"] = n.Migration.Description,
                ["applied_at"] = n.Migration.AppliedAt?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", System.Globalization.CultureInfo.InvariantCulture),
            })]),
            ["checked"] = checks.Count > 0,
            ["sql"] = Migrations.Sum(m => m.Check?.Sql.Count ?? 0),
            ["warnings"] = new JsonArray([.. Migrations.SelectMany(m => (m.Check?.Warnings ?? []).Select(w => (JsonNode)new JsonObject
            {
                ["database"] = m.Database, ["file"] = w.File, ["operation"] = w.Operation, ["kind"] = w.Kind, ["target"] = w.Target, ["message"] = w.Message,
            }))]),
            ["confirm"] = new JsonArray([.. MigrationConfirm.Select(n => (JsonNode)n)]),
            ["closed_tables"] = new JsonArray([.. Migrations.SelectMany(m => m.ClosedTables.Select(t => (JsonNode)new JsonObject { ["database"] = m.Database, ["table"] = t }))]),
            ["refused"] = CheckRefusals.FirstOrDefault()?.DeepClone(),
        };

        return new JsonObject
        {
            ["project"] = new JsonObject { ["id"] = Project.Id, ["name"] = Project.Name },
            ["changes"] = new JsonArray([.. Changes.Select(c => (JsonNode)c.ToJson())]),
            ["migrations"] = migrations,
            ["secrets"] = new JsonObject
            {
                ["missing"] = new JsonArray([.. Diff.MissingSecrets.Select(n => (JsonNode)n)]),
                ["unlisted"] = new JsonArray([.. Diff.UnlistedSecrets.Select(n => (JsonNode)n)]),
            },
            ["unmanaged"] = new JsonArray([.. Diff.Unmanaged.Select(n => (JsonNode)n)]),
            ["skipped"] = new JsonArray([.. State.Skipped.Select(s => (JsonNode)new JsonObject { ["section"] = s.Section, ["code"] = s.Code })]),
            ["summary"] = Summary(),
            ["digest"] = Digest,
            ["dry_run"] = dryRun,
        };
    }

    public JsonObject Summary() => new()
    {
        ["create"] = Changes.Count(c => c.Action == ChangeAction.Create),
        ["update"] = Changes.Count(c => c.Action == ChangeAction.Update),
        ["delete"] = Changes.Count(c => c.Action == ChangeAction.Delete),
        ["deploy"] = Changes.Count(c => c.Action == ChangeAction.Deploy),
        ["approval"] = Changes.Count(c => c.Action == ChangeAction.RequestDelete),
        ["person"] = Changes.Count(c => c.Who == Who.Person),
    };

    /// <summary>AC-12: the digest of the project, the changes, the pending files, the migrations not in files and the env URL hashes.</summary>
    public string ComputeDigest() => ConfigDiff.Digest(ConfigDiff.Canonical(new JsonObject
    {
        ["project"] = Project.Id,
        ["changes"] = new JsonArray([.. Changes.Select(c => (JsonNode)c.ToJson(withChecks: false))]),
        ["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)new JsonObject
        {
            ["database"] = p.Database.Database, ["file"] = p.File.File.File, ["sha256"] = p.File.File.Sha256,
        })]),
        ["not_in_files"] = new JsonArray([.. NotInFiles.Select(n => (JsonNode)$"{n.Database.Database}/{n.Migration.Id}")]),
        ["env_urls"] = new JsonObject([.. Diff.EnvUrlHashes.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]),
    }));

    /// <summary>
    /// The plan as text lines (AC-7). Each one is cleaned: a server's refusal and a name repeat what the files say
    /// (spec 0104, AC-5).
    /// </summary>
    public IEnumerable<string> TextLines() => Lines().Select(MigrationChanges.Clean);

    private IEnumerable<string> Lines()
    {
        yield return Project.Name is { } projectName ? $"Plan for {projectName} ({Project.Id}):" : $"Plan for {Project.Id}:";
        foreach (var change in Changes)
        {
            yield return "  " + change.Line();
            foreach (var field in change.FieldLines())
            {
                yield return "  " + field;
            }

            if (change.Refused is { } refused)
            {
                yield return $"      refused: {refused["code"]}: {refused["detail"]}";
                if (refused["hint"] is JsonValue hint)
                {
                    yield return $"      hint: {hint}";
                }

                foreach (var error in (refused["errors"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    yield return $"      {error["field"]}: {error["detail"]}";
                }
            }
        }

        var pending = Pending;
        if (pending.Count > 0)
        {
            yield return $"  Migrations: {pending.Count} pending file{(pending.Count == 1 ? "" : "s")}:";
            foreach (var database in Migrations.Where(m => m.Pending.Count > 0))
            {
                foreach (var file in database.Pending)
                {
                    yield return $"    {database.Shown(file.File.File)} ({file.File.Operations.Count} operation{(file.File.Operations.Count == 1 ? "" : "s")})";
                    foreach (var change in database.ChangesOf(file))
                    {
                        yield return $"      {change.Sign} {change.Text}";
                    }
                }

                if (database.Check is { Checked: true } check)
                {
                    yield return $"    Checked{database.Of}: {check.Sql.Count} SQL statement{(check.Sql.Count == 1 ? "" : "s")}.";
                    foreach (var warning in check.Warnings)
                    {
                        yield return $"    Warning: {database.Shown(warning.File)}, operation {warning.Operation}: {warning.Message}";
                    }
                }
                else if (database.CheckRefused is { } refused)
                {
                    yield return $"    refused{database.Of}: {refused["code"]}: {refused["detail"]}";
                    foreach (var error in (refused["errors"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        yield return $"      {error["field"]}: {error["detail"]}";
                    }
                }
                else
                {
                    yield return database.Created
                        ? $"    Each file{database.Of} is checked when it is applied, after the database is created."
                        : $"    Each file{database.Of} is checked when it is applied.";
                }
            }

            if (MigrationChanges.ClosedText(ClosedNames) is { } closed)
            {
                yield return $"    Note: {closed}";
            }

            if (MigrationConfirm.Count > 0)
            {
                yield return $"    Deletes data: {string.Join(", ", MigrationConfirm.Select(MigrationChanges.Printable))}. Confirm each with --confirm <name>.";
            }
        }

        foreach (var database in Migrations.Where(m => m.Waiting > 0))
        {
            yield return $"  {database.Waiting} migration file{(database.Waiting == 1 ? "" : "s")}{database.Of} wait{(database.Waiting == 1 ? "s" : "")} until a person creates the database.";
        }

        foreach (var (database, migration) in NotInFiles)
        {
            yield return $"  Not in your files: migration {migration.Id}{database.Of} ({migration.Description ?? "no description"}). Run orvano db pull{database.Flag} to add it to your files.";
        }

        foreach (var name in Diff.MissingSecrets)
        {
            yield return $"  Missing secret {name}: run orvano secrets set {name}.";
        }

        if (Diff.UnlistedSecrets.Count > 0)
        {
            yield return $"  Secrets the file does not list (kept): {string.Join(", ", Diff.UnlistedSecrets)}.";
        }

        if (Diff.Unmanaged.Count > 0)
        {
            yield return $"  Not managed (left out of orvano.json): {string.Join(", ", Diff.Unmanaged)}.";
        }

        foreach (var skipped in State.Skipped)
        {
            yield return $"  Skipped {skipped.Section}: this token cannot read it ({skipped.Code}); a person plans it.";
        }

        var s = Summary();
        yield return !HasWork
            ? State.Skipped.Count > 0 ? "No changes in the parts this token can read."
                : NotInFiles.Count > 0 || Diff.MissingSecrets.Count > 0 ? "No changes to apply, but the project differs from your files as listed above."
                : "No changes. The project matches your files."
            : $"{s["create"]} to create, {s["update"]} to update, {s["delete"]} to delete, {s["deploy"]} to deploy, {pending.Count} migration file{(pending.Count == 1 ? "" : "s")}"
                + (Agent ? $", {s["approval"]} approval request{((int)s["approval"]! == 1 ? "" : "s")}, {s["person"]} for a person." : ".");
    }
}

/// <summary>One database's part of the migration step (spec 0094, AC-23): its pending files, its drift and its check.</summary>
internal sealed class DatabaseMigrations
{
    public required string Database { get; init; }

    /// <summary>The folder its files are in.</summary>
    public required string Folder { get; init; }

    /// <summary>Whether the plan creates the database, so nothing is applied yet and no check runs before the apply.</summary>
    public bool Created { get; init; }

    public required IReadOnlyList<FileState> Pending { get; set; }

    /// <summary>How many files wait because a person has to create the database first; they are in no step of this run.</summary>
    public int Waiting { get; set; }

    public required IReadOnlyList<MigrationBody> NotInFiles { get; init; }

    /// <summary>The check of every pending operation (AC-8), when it ran.</summary>
    public MigrateUpCheckResult? Check { get; set; }

    /// <summary>The refusal of that check.</summary>
    public JsonObject? CheckRefused { get; set; }

    /// <summary>What a pending file does, one line per operation (spec 0104, AC-4): from the check when it ran, else from the file.</summary>
    public IReadOnlyList<ChangeLine> ChangesOf(FileState file) =>
        (_files ??= Check?.Pending ?? MigrationChanges.Files(Pending, null)).First(f => f.File == file.File.File).Changes;

    /// <summary>The tables the pending files create that no app user can see (spec 0104, AC-7).</summary>
    public IReadOnlyList<string> ClosedTables => _closed ??= MigrationChanges.ClosedTables(Pending.SelectMany(p => p.File.Operations));

    /// <summary>A table as the output names it: <c>notes</c> for default, <c>analytics.notes</c> for another.</summary>
    public string Named(string table) => IsDefault ? table : $"{Database}.{table}";

    private IReadOnlyList<PendingFile>? _files;

    private IReadOnlyList<string>? _closed;

    private bool IsDefault => Database == ConfigExport.DefaultDatabase;

    /// <summary>A file as the output names it: <c>2026..._x.json</c> for default, <c>analytics/2026..._x.json</c> for another.</summary>
    public string Shown(string file) => IsDefault ? file : $"{Database}/{file}";

    /// <summary>The words that name the database in a line about it: empty for default, <c> in analytics</c> for another.</summary>
    public string Of => IsDefault ? "" : $" in {Database}";

    /// <summary>The <c>db pull</c> flag that names it: empty for default.</summary>
    public string Flag => IsDefault ? "" : $" --database {Database}";
}

/// <summary>Works out a plan: the file, the migration files, the project's state, the diff and the checks (AC-7 to AC-10).</summary>
internal static class ConfigPlanner
{
    public sealed record Options(bool SetSecrets, bool DeployAll);

    public static async Task<ConfigPlan> BuildAsync(CliContext context, Options options, CancellationToken cancellationToken)
    {
        // Nothing is sent before the files read cleanly (AC-1).
        var root = context.Root;
        var file = ConfigFile.Read(root);
        var databaseManaged = ConfigDiff.SectionOf(file, ConfigSections.Database) is not null;
        var folders = databaseManaged ? ReadFolders(root) : new Dictionary<string, IReadOnlyList<MigrationFile>>();

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        var api = session.Api;
        try
        {
            var project = session.Project;
            var agent = context.ResolveCredential(context.ResolveInstance()).IsAgent;
            var sections = ConfigSections.All.Where(s => ConfigDiff.SectionOf(file, s) is not null).ToHashSet(StringComparer.Ordinal);
            ProjectState state = null!;
            await DbCommands.InProjectAsync(project, async () =>
                state = await ProjectState.ReadAsync(api, project, agent, sections, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

            var diff = ConfigDiff.Diff(file, state, new DiffOptions(agent, options.SetSecrets, options.DeployAll, context.Env, root.Path));
            var migrations = databaseManaged && state.AppliedBy is { } applied ? Migrations(root, folders, state, applied, diff) : [];

            var plan = new ConfigPlan
            {
                Api = api,
                Project = project,
                Agent = agent,
                State = state,
                Diff = diff,
                DatabaseManaged = databaseManaged,
                Migrations = migrations,
            };
            await CheckAsync(plan, cancellationToken).ConfigureAwait(false);
            plan.Digest = plan.ComputeDigest();
            return plan;
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The migration files of every database (spec 0094, AC-23): <c>orvano/migrations/*.json</c> for <c>default</c>, and
    /// each subfolder's for the database it names. A subfolder named <c>default</c>, or whose name breaks the grammar, is
    /// refused here, before anything is sent.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<MigrationFile>> ReadFolders(ProjectRoot root)
    {
        var folders = new SortedDictionary<string, IReadOnlyList<MigrationFile>>(StringComparer.Ordinal)
        {
            [ConfigExport.DefaultDatabase] = MigrationFiles.Read(root.MigrationsFolder),
        };
        if (!Directory.Exists(root.MigrationsFolder))
        {
            return folders;
        }

        var problems = new List<CliFieldError>();
        foreach (var name in Directory.EnumerateDirectories(root.MigrationsFolder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
        {
            if (name == ConfigExport.DefaultDatabase)
            {
                problems.Add(new CliFieldError(FolderPath(name), "default_folder",
                    "is not used: the default database's migration files are in orvano/migrations/ itself. Move them there and remove the folder."));
            }
            else if (!Orvano.Wire.Mcp.McpResources.IsDatabaseName(name))
            {
                problems.Add(new CliFieldError(FolderPath(name), "invalid_database_name",
                    "is not a database name (1 to 32 lowercase letters, digits and underscores, starting with a letter), and every folder in orvano/migrations/ is read as a database's migrations. Rename or move the folder."));
            }
            else
            {
                folders[name] = MigrationFiles.Read(Path.Combine(root.MigrationsFolder, name));
            }
        }

        return problems.Count > 0 ? throw CliErrors.OrvanoJsonInvalid(ConfigFile.Name, problems) : folders;
    }

    /// <summary>A migrations subfolder as messages name it: <c>orvano/migrations/analytics</c>.</summary>
    internal static string FolderPath(string database) => $"{ConfigExport.MigrationsFolder}/{database}";

    // Each database's pending files and drift: default first, then by name. A database this plan creates has every file
    // pending; one it deletes is left out, files and history alike.
    private static List<DatabaseMigrations> Migrations(ProjectRoot root, IReadOnlyDictionary<string, IReadOnlyList<MigrationFile>> folders, ProjectState state,
        IReadOnlyDictionary<string, IReadOnlyList<MigrationBody>> applied, DiffResult diff)
    {
        var created = diff.Changes.Where(c => c.Section == ConfigSections.Databases && c.Action == ChangeAction.Create).Select(c => c.Key!).ToHashSet(StringComparer.Ordinal);
        var deleted = diff.Changes.Where(c => c.Section == ConfigSections.Databases && c.IsDelete).Select(c => c.Key!).ToHashSet(StringComparer.Ordinal);
        var known = (state.DatabaseNames ?? [ConfigExport.DefaultDatabase]).ToHashSet(StringComparer.Ordinal);

        var problems = folders.Keys.Where(n => !known.Contains(n) && !created.Contains(n))
            .Select(n => new CliFieldError(FolderPath(n), "unknown_database",
                $"names no database the project has or this plan creates (every folder in orvano/migrations/ is read as a database's migrations). Add {{\"name\": \"{n}\"}} to databases in orvano.json, or move the folder out."))
            .ToList();
        if (problems.Count > 0)
        {
            throw CliErrors.OrvanoJsonInvalid(ConfigFile.Name, problems);
        }

        var names = new[] { ConfigExport.DefaultDatabase }
            .Concat(applied.Keys.Concat(created).Where(n => n != ConfigExport.DefaultDatabase).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            .Where(n => !deleted.Contains(n));
        var result = new List<DatabaseMigrations>();
        foreach (var name in names)
        {
            var files = folders.GetValueOrDefault(name) ?? [];
            var (matched, remote) = MigrationFiles.Match(files, applied.GetValueOrDefault(name) ?? []);
            var pending = matched.Where(f => f.Applied is null).ToList();
            var database = new DatabaseMigrations
            {
                Database = name,
                Folder = DbCommands.FolderOf(root, name),
                Created = created.Contains(name),
                Pending = pending,
                NotInFiles = remote,
            };
            if (pending.FirstOrDefault(f => f.File.Operations.Count == 0) is { } empty)
            {
                throw CliErrors.MigrationFileInvalid(database.Shown(empty.File.File), "it has no operations. Add operations or delete the file.");
            }

            result.Add(database);
        }

        return result;
    }

    /// <summary>AC-10: sends each change the caller makes itself with <c>Orvano-Dry-Run</c>; AC-8: checks the pending operations.</summary>
    private static async Task CheckAsync(ConfigPlan plan, CancellationToken cancellationToken)
    {
        var api = plan.Api;
        var project = plan.Project;
        foreach (var change in plan.Changes.Where(c => c.Who == Who.You && !c.DependsOnCreate && c.Action != ChangeAction.Deploy))
        {
            var answer = await api.RawAsync(change.Method!, change.Path!, Content(change.Body), new CallOptions { Project = project.Id, DryRun = true },
                cancellationToken, problems: true).ConfigureAwait(false);
            if (answer.Problem is not { } problem)
            {
                change.Checked = true;
                continue;
            }

            if (problem.Status == 401)
            {
                throw problem;
            }

            if (plan.Agent && problem.Status == 403)
            {
                // AC-10: a change this token may not make itself is a person's.
                change.Who = Who.Person;
                continue;
            }

            change.Refused = Refusal(problem);
        }

        // AC-10: what waits for a create a person has to make is that person's too.
        var byPerson = plan.Changes.Where(c => c.Action == ChangeAction.Create && c.Who == Who.Person).ToList();
        foreach (var change in plan.Changes.Where(c => c.DependsOnCreate && c.Function is not null))
        {
            if (byPerson.Any(c => c.Section == ConfigSections.Functions && c.Key == change.Function))
            {
                change.Who = Who.Person;
            }
        }

        foreach (var database in plan.Migrations.Where(m => m.Created))
        {
            if (byPerson.Any(c => c.Section == ConfigSections.Databases && c.Key == database.Database))
            {
                (database.Waiting, database.Pending) = (database.Pending.Count, []);
            }
        }

        var needed = new List<string>();
        var local = new List<string>();
        var bucketCreate = plan.Changes.Any(c => c.Section == ConfigSections.Buckets && c.Action == ChangeAction.Create);
        foreach (var database in plan.Migrations.Where(m => m.Pending.Count > 0))
        {
            var allOperations = database.Pending.SelectMany(p => p.File.Operations).ToList();
            needed.AddRange(MigrationFiles.LocalConfirm(allOperations));
            local.AddRange(database.Pending.SelectMany(p => MigrationFiles.LocalConfirm(p.File.Operations)));

            // A database this plan creates does not exist yet, so its files are checked when they are applied.
            if (!database.Created && !bucketCreate && allOperations.Count <= MigrationFiles.MaxOperations)
            {
                try
                {
                    database.Check = await MigrationRunner.CheckAsync(api, project, database.Database, database.Pending, cancellationToken).ConfigureAwait(false);
                    needed.AddRange(database.Check.Confirm);
                }
                catch (CliException e) when (e.FromApi && e.Status != 401)
                {
                    database.CheckRefused = Refusal(e);
                }
            }
        }

        plan.MigrationConfirm = [.. needed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        plan.AutoConfirmed = local.Where(n => !plan.MigrationConfirm.Contains(n)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A request body, built again for each attempt.</summary>
    public static Func<HttpContent>? Content(JsonObject? body) =>
        body is null ? null : () => new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// <summary>A refusal for the document, its text passed through <see cref="ConfigSecrets"/> (AC-28).</summary>
    public static JsonObject Refusal(CliException problem) => new()
    {
        ["code"] = problem.Code,
        ["status"] = problem.Status,
        ["detail"] = ConfigSecrets.Scrub(problem.Detail),
        ["hint"] = problem.Hint is null ? null : ConfigSecrets.Scrub(problem.Hint),
        ["errors"] = new JsonArray([.. problem.Errors.Select(e => (JsonNode)new JsonObject
        {
            ["field"] = e.Field, ["code"] = e.Code, ["detail"] = ConfigSecrets.Scrub(e.Detail),
        })]),
    };

    /// <summary>AC-10: the error a refused plan stops with: <c>cli.plan_invalid</c>, or the first 401, 403 or 404 class when every refusal is one.</summary>
    public static CliException? RefusalError(ConfigPlan plan)
    {
        var refusals = plan.Refused.Select(c => c.Refused!).Concat(plan.CheckRefusals).ToList();
        if (refusals.Count == 0)
        {
            return null;
        }

        var statuses = refusals.Select(r => r["status"]?.GetValue<int>() ?? 0).ToList();
        if (statuses.All(s => s is 401 or 403 or 404))
        {
            var first = refusals[0];
            return new CliException(first["code"]!.GetValue<string>(), first["detail"]!.GetValue<string>(), first["hint"]?.GetValue<string>(),
                ExitCodes.ForProblem(statuses[0], first["code"]!.GetValue<string>()), statuses[0]);
        }

        return CliErrors.PlanInvalid(refusals.Count);
    }
}
