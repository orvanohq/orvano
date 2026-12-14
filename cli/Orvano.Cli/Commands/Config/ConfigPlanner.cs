using System.Security.Cryptography;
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

    public required IReadOnlyList<FileState> Pending { get; init; }

    /// <summary>The SHA-256 of each pending file's bytes, by file.</summary>
    public required IReadOnlyDictionary<string, string> PendingHashes { get; init; }

    public required IReadOnlyList<MigrationBody> NotInFiles { get; init; }

    /// <summary>The check of every pending operation (AC-8), when it ran.</summary>
    public MigrateUpCheckResult? Check { get; set; }

    /// <summary>The refusal of that check.</summary>
    public JsonObject? CheckRefused { get; set; }

    /// <summary>The names the pending files need confirmed (AC-14, AC-15).</summary>
    public IReadOnlyList<string> MigrationConfirm { get; set; } = [];

    /// <summary>Names a file's own plan asks for that name a table an earlier file of this run creates (AC-15).</summary>
    public IReadOnlySet<string> AutoConfirmed { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    public string Digest { get; set; } = "";

    public bool HasWork => Changes.Count > 0 || Pending.Count > 0;

    public IEnumerable<ConfigChange> Refused => Changes.Where(c => c.Refused is not null);

    /// <summary>Every name the run needs confirmed: deletes the caller sends and the migrations' drops.</summary>
    public IReadOnlyList<string> ConfirmNames => [.. Changes.Where(c => c.Confirm is not null && c.Who != Who.Person).Select(c => c.Confirm!)
        .Concat(MigrationConfirm).Distinct(StringComparer.Ordinal)];

    public void Dispose() => Api.Dispose();

    /// <summary>The plan document (*Plan document*).</summary>
    public JsonObject ToDocument(bool dryRun)
    {
        var migrations = new JsonObject
        {
            ["managed"] = DatabaseManaged,
            ["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)new JsonObject
            {
                ["file"] = p.File.File,
                ["operations"] = p.File.Operations.Count,
                ["sha256"] = PendingHashes[p.File.File],
            })]),
            ["not_in_files"] = new JsonArray([.. NotInFiles.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id,
                ["description"] = m.Description,
                ["applied_at"] = m.AppliedAt?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", System.Globalization.CultureInfo.InvariantCulture),
            })]),
            ["checked"] = Check is { Sql.Count: > 0 },
            ["sql"] = Check?.Sql.Count ?? 0,
            ["warnings"] = new JsonArray([.. (Check?.Warnings ?? []).Select(w => (JsonNode)new JsonObject
            {
                ["file"] = w.File, ["operation"] = w.Operation, ["kind"] = w.Kind, ["target"] = w.Target, ["message"] = w.Message,
            })]),
            ["confirm"] = new JsonArray([.. MigrationConfirm.Select(n => (JsonNode)n)]),
            ["refused"] = CheckRefused?.DeepClone(),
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
        ["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)new JsonObject { ["file"] = p.File.File, ["sha256"] = PendingHashes[p.File.File] })]),
        ["not_in_files"] = new JsonArray([.. NotInFiles.Select(m => (JsonNode)m.Id)]),
        ["env_urls"] = new JsonObject([.. Diff.EnvUrlHashes.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))]),
    }));

    /// <summary>The plan as text lines (AC-7).</summary>
    public IEnumerable<string> TextLines()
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

        if (Pending.Count > 0)
        {
            yield return $"  Migrations: {Pending.Count} pending file{(Pending.Count == 1 ? "" : "s")}:";
            foreach (var file in Pending)
            {
                yield return $"    {file.File.File} ({file.File.Operations.Count} operation{(file.File.Operations.Count == 1 ? "" : "s")})";
            }

            if (Check is { Sql.Count: > 0 } check)
            {
                yield return $"    Checked: {check.Sql.Count} SQL statement{(check.Sql.Count == 1 ? "" : "s")}.";
                foreach (var warning in check.Warnings)
                {
                    yield return $"    Warning: {warning.File}, operation {warning.Operation}: {warning.Message}";
                }
            }
            else if (CheckRefused is { } refused)
            {
                yield return $"    refused: {refused["code"]}: {refused["detail"]}";
                foreach (var error in (refused["errors"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    yield return $"      {error["field"]}: {error["detail"]}";
                }
            }
            else
            {
                yield return "    Each file is checked when it is applied.";
            }

            if (MigrationConfirm.Count > 0)
            {
                yield return $"    Needs confirmation: {string.Join(", ", MigrationConfirm)}.";
            }
        }

        foreach (var migration in NotInFiles)
        {
            yield return $"  Not in your files: migration {migration.Id} ({migration.Description ?? "no description"}). Run orvano db pull to add it to your files.";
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
            : $"{s["create"]} to create, {s["update"]} to update, {s["delete"]} to delete, {s["deploy"]} to deploy, {Pending.Count} migration file{(Pending.Count == 1 ? "" : "s")}"
                + (Agent ? $", {s["approval"]} approval request{((int)s["approval"]! == 1 ? "" : "s")}, {s["person"]} for a person." : ".");
    }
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
        var files = databaseManaged ? MigrationFiles.Read(root.MigrationsFolder) : [];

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

            IReadOnlyList<FileState> pending = [];
            IReadOnlyList<MigrationBody> notInFiles = [];
            if (databaseManaged && state.Applied is { } applied)
            {
                var (matched, remote) = MigrationFiles.Match(files, applied);
                pending = [.. matched.Where(f => f.Applied is null)];
                notInFiles = remote;
                if (pending.FirstOrDefault(f => f.File.Operations.Count == 0) is { } empty)
                {
                    throw CliErrors.MigrationFileInvalid(empty.File.File, "it has no operations. Add operations or delete the file.");
                }
            }

            var plan = new ConfigPlan
            {
                Api = api,
                Project = project,
                Agent = agent,
                State = state,
                Diff = diff,
                DatabaseManaged = databaseManaged,
                Pending = pending,
                PendingHashes = pending.ToDictionary(p => p.File.File,
                    p => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root.MigrationsFolder, p.File.File)))), StringComparer.Ordinal),
                NotInFiles = notInFiles,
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

        if (plan.Pending.Count == 0)
        {
            return;
        }

        var allOperations = plan.Pending.SelectMany(p => p.File.Operations).ToList();
        var cumulative = MigrationFiles.LocalConfirm(allOperations);
        var bucketCreate = plan.Changes.Any(c => c.Section == ConfigSections.Buckets && c.Action == ChangeAction.Create);
        if (!bucketCreate && allOperations.Count <= MigrationFiles.MaxOperations)
        {
            try
            {
                plan.Check = await MigrationRunner.CheckAsync(api, project, plan.Pending, cancellationToken).ConfigureAwait(false);
            }
            catch (CliException e) when (e.FromApi && e.Status != 401)
            {
                plan.CheckRefused = Refusal(e);
            }
        }

        var needed = (plan.Check?.Confirm ?? []).Concat(cumulative).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        plan.MigrationConfirm = needed;
        plan.AutoConfirmed = plan.Pending.SelectMany(p => MigrationFiles.LocalConfirm(p.File.Operations))
            .Where(n => !needed.Contains(n)).ToHashSet(StringComparer.Ordinal);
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
        var refusals = plan.Refused.Select(c => c.Refused!).Concat(plan.CheckRefused is null ? [] : [plan.CheckRefused]).ToList();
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
