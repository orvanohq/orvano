using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db migrate new &lt;name&gt;</c> (spec 0031, AC-15): writes an empty migration file and prints its path.
/// Calls no server.
/// </summary>
internal static class MigrateNewCommand
{
    private static readonly Argument<string> Name = new("name") { Description = "What the migration does, such as add_posts: lowercase letters, digits and underscores." };

    public static Command Create(CliHost host)
    {
        var command = new Command("new", "Write an empty migration file, orvano/migrations/<time>_<name>.json (orvano/migrations/<database>/ for another database), to fill with operations.") { Name, DbCommands.Database };
        command.SetAction(Cli.Action(host, Run));
        return command;
    }

    private static Task Run(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var name = parse.GetValue(Name)!;
        if (!MigrationFiles.NameShape().IsMatch(name))
        {
            throw CliErrors.Usage($"{name} is not a migration name.", "Use 1 to 63 lowercase letters, digits and underscores, starting with a letter or digit, such as add_posts.");
        }

        var stamp = context.Host.Time.GetUtcNow().UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var database = DbCommands.DatabaseOf(parse);
        var folder = DbCommands.FolderOf(context.Root, database);
        var path = Path.Combine(folder, $"{stamp}_{name}.json");
        if (File.Exists(path))
        {
            throw CliErrors.MigrationExists(path);
        }

        if (!context.DryRun)
        {
            Directory.CreateDirectory(folder);
            Write(path, stream => stream.Write("{\n  \"operations\": []\n}\n"u8));
        }

        var result = new MigrateNewResult(context.DryRun ? true : null, path, name);
        context.Output.Result(result, CliJsonContext.Default.MigrateNewResult, text => text.WriteLine(context.DryRun
            ? $"Dry run: would write {path}. Nothing was written."
            : $"Wrote {path}. Add operations to it, then run orvano db migrate up{(database == "default" ? "" : " --database " + database)}."));
        return Task.CompletedTask;
    }

    /// <summary>Writes a new file whole or not at all, and never over one that is there.</summary>
    internal static void Write(string path, Action<Stream> write)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                write(stream);
            }

            try
            {
                File.Move(temporary, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                throw CliErrors.MigrationExists(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.WriteFailed(path, e.Message, "command");
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
