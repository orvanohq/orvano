using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Config;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db pull</c> (spec 0075, AC-24): writes each applied migration no file matches into
/// <c>orvano/migrations/</c>, so the files hold the project's whole history.
/// </summary>
internal static class DbPullCommand
{
    /// <summary>The longest slug in a pulled file name.</summary>
    public const int MaxSlug = 40;

    public static Command Create(CliHost host)
    {
        var command = new Command("pull", "Write a database's applied migrations that no file holds into orvano/migrations/ (orvano/migrations/<database>/ for another database).") { DbCommands.Database };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var database = DbCommands.DatabaseOf(parse);
        var files = MigrationFiles.Read(DbCommands.FolderOf(context.Root, database));
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        JsonObject result = null!;
        await DbCommands.InProjectAsync(session.Project, async () =>
        {
            var applied = await DbCommands.ListAppliedAsync(api, session.Project, database, cancellationToken).ConfigureAwait(false);
            result = await PullAsync(context, api, session.Project, database, files, applied, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        context.Output.Result(result, output => Print(output, result));
    }

    /// <summary>Writes the files (unless <c>--dry-run</c>) and answers <c>{"written", "dry_run"}</c>.</summary>
    public static async Task<JsonObject> PullAsync(CliContext context, ApiClient api, ProjectRef project, string database, IReadOnlyList<MigrationFile> files,
        IReadOnlyList<MigrationBody> applied, CancellationToken cancellationToken)
    {
        var (_, remote) = MigrationFiles.Match(files, applied);
        var folder = DbCommands.FolderOf(context.Root, database);
        var taken = files.Select(f => f.File).ToHashSet(StringComparer.Ordinal);
        var times = Times(applied);
        var written = new JsonArray();
        foreach (var migration in remote)
        {
            var operations = migration.Operations;
            if (operations is null)
            {
                var full = await api.GetAsync($"{DbCommands.Base(database)}/migrations/{Uri.EscapeDataString(migration.Id)}", CliJsonContext.Default.MigrationBody, cancellationToken,
                    DbCommands.InProject(project)).ConfigureAwait(false);
                operations = full.Operations ?? [];
            }

            var stem = $"{times[migration.Id].ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}_{Slug(migration.Description)}";
            var name = stem + ".json";
            for (var n = 2; taken.Contains(name) || File.Exists(Path.Combine(folder, name)); n++)
            {
                name = $"{stem}_{n.ToString(CultureInfo.InvariantCulture)}.json";
            }

            taken.Add(name);
            var document = new JsonObject();
            if (migration.Description != name[..^".json".Length])
            {
                document["description"] = migration.Description;
            }

            document["operations"] = new JsonArray([.. operations.Select(MigrationFiles.WithoutNulls)]);
            if (!context.DryRun)
            {
                Directory.CreateDirectory(folder);
                ConfigFile.WriteText(Path.Combine(folder, name), ConfigExport.Write(document));
            }

            written.Add((JsonNode)new JsonObject { ["file"] = database == "default" ? name : database + "/" + name, ["migration_id"] = migration.Id, ["description"] = migration.Description });
        }

        return new JsonObject { ["written"] = written, ["dry_run"] = context.DryRun };
    }

    public static void Print(TextWriter output, JsonObject result)
    {
        var written = result["written"] as JsonArray ?? [];
        var dry = result["dry_run"]?.GetValue<bool>() == true;
        if (written.Count == 0)
        {
            output.WriteLine("Every applied migration is in your files.");
            return;
        }

        foreach (var file in written.OfType<JsonObject>())
        {
            output.WriteLine($"{(dry ? "Would write" : "Wrote")} orvano/migrations/{file["file"]} ({file["migration_id"]}).");
        }

        if (dry)
        {
            output.WriteLine("Dry run: nothing was written.");
        }
    }

    /// <summary>
    /// The description as a file name part: lowercase, runs of other characters as <c>_</c>, at most 40; <c>pulled</c>
    /// when empty. A description that is itself a file name (<c>20261208120000_add_posts</c>) loses its time first.
    /// </summary>
    public static string Slug(string? description)
    {
        var source = description ?? "";
        if (source.Length > 15 && source[14] == '_' && source[..14].All(char.IsAsciiDigit))
        {
            source = source[15..];
        }

        var text = new StringBuilder();
        foreach (var c in source.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                text.Append(c);
            }
            else if (text.Length > 0 && text[^1] != '_')
            {
                text.Append('_');
            }
        }

        var slug = text.ToString().Trim('_');
        if (slug.Length > MaxSlug)
        {
            slug = slug[..MaxSlug].Trim('_');
        }

        return slug.Length == 0 ? "pulled" : slug;
    }

    // Each applied migration's time in whole seconds, UTC, each later than the one before it in applied order.
    private static Dictionary<string, DateTime> Times(IReadOnlyList<MigrationBody> applied)
    {
        var times = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        DateTime? last = null;
        foreach (var migration in applied.OrderBy(m => m.AppliedAt ?? m.CreatedAt).ThenBy(m => m.Version ?? long.MaxValue))
        {
            var at = (migration.AppliedAt ?? migration.CreatedAt).UtcDateTime;
            var time = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, at.Second, DateTimeKind.Utc);
            if (last is { } previous && time <= previous)
            {
                time = previous.AddSeconds(1);
            }

            times[migration.Id] = time;
            last = time;
        }

        return times;
    }
}
