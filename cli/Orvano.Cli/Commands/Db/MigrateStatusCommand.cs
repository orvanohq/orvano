using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db migrate status</c> (spec 0031, AC-16): each local file as applied or pending, out of order files, and
/// applied migrations no file matches. Changes nothing.
/// </summary>
internal static class MigrateStatusCommand
{
    private static string DbFlag(string database) => database == "default" ? "" : " --database " + database;

    public static Command Create(CliHost host)
    {
        var command = new Command("status", "Show which migration files a database has applied and which are pending.") { DbCommands.Database };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        // The files are checked before any call, so a broken file fails fast and offline.
        var database = DbCommands.DatabaseOf(parse);
        var folder = DbCommands.FolderOf(context.Root, database);
        var files = MigrationFiles.Read(folder);
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);

        IReadOnlyList<MigrationBody> applied = [];
        long version = 0;
        await DbCommands.InProjectAsync(project, async () =>
        {
            applied = await DbCommands.ListAppliedAsync(api, project, database, cancellationToken).ConfigureAwait(false);
            version = await DbCommands.SchemaVersionAsync(api, project, database, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var (states, remoteOnly) = MigrationFiles.Match(files, applied);
        var result = new MigrateStatusResult(
            context.DryRun ? true : null,
            project,
            version,
            states.Count(s => s.Applied is null),
            [.. states.Select(s => new FileStatus(s.File.File, s.Applied is null ? "pending" : "applied", s.OutOfOrder, s.Applied?.Id, s.Applied?.Version, s.Applied?.AppliedAt))],
            [.. remoteOnly.Select(m => new RemoteOnly(m.Id, m.Description, m.Version, m.AppliedAt))]);

        context.Output.Result(result, CliJsonContext.Default.MigrateStatusResult, text =>
        {
            text.WriteLine($"Project {project.Name ?? project.Id} ({project.Id}), database {database}, schema version {version}.");
            if (result.Migrations.Count == 0)
            {
                text.WriteLine($"No migration files in {folder}. Run orvano db migrate new <name>{DbFlag(database)} to start one.");
            }

            foreach (var file in result.Migrations)
            {
                text.WriteLine(file.State == "applied"
                    ? $"  applied  {file.File}  {file.MigrationId}, version {file.Version}, {file.AppliedAt?.UtcDateTime:yyyy-MM-dd HH:mm} UTC"
                    : $"  pending  {file.File}{(file.OutOfOrder ? "  (out of order: it sorts before an applied file)" : "")}");
            }

            foreach (var remote in result.RemoteOnly)
            {
                text.WriteLine($"  remote   {remote.MigrationId}, version {remote.Version}: applied on the server, no file here{(remote.Description is { } d ? $" (description {d})" : "")}");
            }

            text.WriteLine(result.Pending == 0 ? "Everything is applied." : $"{result.Pending} pending. Run orvano db migrate up{DbFlag(database)} to apply.");
        });
    }
}
