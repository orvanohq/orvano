using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>What <see cref="ConfigPull"/> read: the reads, the export and its bytes, and the migrations <c>db pull</c> wrote.</summary>
internal sealed record PulledConfig(ProjectState State, ConfigExportResult Export, string Text, JsonObject Migrations)
{
    /// <summary>The fields <c>pull</c> and <c>init</c> report about the file (spec 0075, AC-25).</summary>
    public JsonObject Fields() => new()
    {
        ["skipped"] = new JsonArray([.. State.Skipped.Select(s => (JsonNode)new JsonObject { ["section"] = s.Section, ["code"] = s.Code })]),
        ["env"] = new JsonArray([.. Export.Env.Select(e => (JsonNode)e)]),
        ["migrations"] = Migrations.DeepClone(),
    };

    /// <summary>The lines <c>pull</c> and <c>init</c> print after the file line.</summary>
    public void Print(TextWriter output)
    {
        DbPullCommand.Print(output, Migrations);
        foreach (var skipped in State.Skipped)
        {
            output.WriteLine($"Skipped {skipped.Section}: this token cannot read it ({skipped.Code}).");
        }

        foreach (var variable in Export.Env)
        {
            output.WriteLine($"Set {variable} before you apply these files to another project.");
        }

        if (Export.Document["functions"] is JsonObject { Count: > 0 })
        {
            output.WriteLine("Function code is not pulled: add source to each function to deploy it with orvano apply.");
        }
    }
}

/// <summary>
/// The one path that writes <c>orvano.json</c> from a project (spec 0075, AC-25), shared by <c>orvano pull</c> and
/// <c>orvano init</c> (spec 0079, AC-6): every section read as the credential, <see cref="ConfigExport"/>, and the applied
/// migrations no file holds written by <c>db pull</c> (unless <c>--dry-run</c>), each database's into its own folder
/// (spec 0094, AC-23).
/// </summary>
internal static class ConfigPull
{
    public static async Task<PulledConfig> ReadAsync(CliContext context, ApiClient api, ProjectRef project, bool agent, IReadOnlyList<MigrationFile> files,
        CancellationToken cancellationToken)
    {
        ProjectState state = null!;
        JsonObject migrations = null!;
        await DbCommands.InProjectAsync(project, async () =>
        {
            state = await ProjectState.ReadAsync(api, project, agent, ConfigSections.All.ToHashSet(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            // Each database's applied migrations go into its own folder (spec 0094, AC-23), default's first.
            var written = new JsonArray();
            foreach (var (database, applied) in state.AppliedBy ?? new Dictionary<string, IReadOnlyList<MigrationBody>>())
            {
                var held = database == ConfigExport.DefaultDatabase ? files : MigrationFiles.Read(DbCommands.FolderOf(context.Root, database));
                var pulled = await DbPullCommand.PullAsync(context, api, project, database, held, applied, cancellationToken).ConfigureAwait(false);
                foreach (var entry in (pulled["written"] as JsonArray ?? []).ToList())
                {
                    written.Add(entry?.DeepClone());
                }
            }

            migrations = new JsonObject { ["written"] = written, ["dry_run"] = context.DryRun };
        }).ConfigureAwait(false);

        var export = ConfigExport.Build(state.Answers);
        return new PulledConfig(state, export, ConfigExport.Write(export.Document), migrations);
    }
}
