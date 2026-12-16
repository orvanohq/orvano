using System.CommandLine;
using System.Text;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Types;

/// <summary>
/// <c>orvano types --lang ts|dart|cs [--out &lt;file&gt;]</c> (spec 0036, AC-7; <c>cs</c> from spec 0073): the project's row types from
/// <c>schema.types</c>, on stdout or written to a file.
/// </summary>
internal static class TypesCommand
{
    private static readonly Option<string> Lang = CreateLang();

    private static readonly Option<string?> Out = new("--out")
    {
        Description = "Write the file here (its folders are created) instead of printing it, such as src/orvano-types.ts.",
    };

    public static Command Create(CliHost host)
    {
        var command = new Command("types", "Generate row types from the project's live schema: TypeScript for createClient<Database>, Dart for orvano.db.table(Tables.posts), or C# for orvano.Db.Table(Tables.Posts).")
        {
            Lang,
            Out,
            DbCommands.Database,
        };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static Option<string> CreateLang()
    {
        var option = new Option<string>("--lang") { Description = "The language: ts, dart or cs.", Required = true };
        option.AcceptOnlyFromAmong("ts", "dart", "cs");
        return option;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var lang = parse.GetValue(Lang)!;
        var database = DbCommands.DatabaseOf(parse);
        var outFlag = parse.GetValue(Out);
        var path = outFlag is null ? null : Path.GetFullPath(outFlag, context.Host.WorkingDirectory);
        if (path is not null && Directory.Exists(path))
        {
            throw CliErrors.InputInvalid($"{outFlag} is a folder.", "Name the file to write, such as src/orvano-types.ts.");
        }

        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);

        DbTypes types = null!;
        await DbCommands.InProjectAsync(project, async () =>
        {
            types = await api.GetAsync($"{DbCommands.Base(database)}/types?lang={lang}", CliJsonContext.Default.DbTypes, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (path is null)
        {
            if (context.Output.Json)
            {
                context.Output.Result(types, CliJsonContext.Default.DbTypes, _ => { });
            }
            else
            {
                context.Host.Out.Write(types.Content);
                context.Host.Out.Flush();
            }

            return;
        }

        if (!context.DryRun)
        {
            Write(path, types.Content);
        }

        context.Output.Result(types, CliJsonContext.Default.DbTypes, text => text.WriteLine(context.DryRun
            ? $"Dry run: would write {path} (schema version {types.SchemaVersion}). Nothing was written."
            : $"Wrote {path} (schema version {types.SchemaVersion})."));
    }

    /// <summary>Writes through a temporary file and a rename, so a reader never sees half a file.</summary>
    private static void Write(string path, string content)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
