using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary><c>orvano db migrate new|up|status</c> (spec 0031, AC-15 to AC-17), <c>orvano db rows</c> (spec 0032, AC-23) <c>orvano db pull</c> (spec 0075, AC-24), and <c>orvano db backup</c> and <c>restore</c> (spec 0092, AC-17).</summary>
internal static class DbCommands
{
    public static Command Create(CliHost host)
    {
        var migrate = new Command("migrate", "Keep the project's tables in step with the migration files in orvano/migrations/.")
        {
            MigrateNewCommand.Create(host),
            MigrateUpCommand.Create(host),
            MigrateStatusCommand.Create(host),
        };
        return new Command("db", "Work with the project's database.")
        {
            migrate, RowsCommand.Create(host), DbPullCommand.Create(host), DbBackupCommands.Backup(host), DbBackupCommands.Restore(host),
        };
    }

    /// <summary>The database every per database command acts on (spec 0094, AC-24); <c>default</c> when not given.</summary>
    public static readonly Option<string> Database = new("--database")
    {
        Description = "The database to act on, such as analytics (default: default). orvano databases list shows them.",
        DefaultValueFactory = _ => "default",
    };

    /// <summary>The checked <c>--database</c> value.</summary>
    public static string DatabaseOf(ParseResult parse)
    {
        var name = parse.GetValue(Database) ?? "default";
        if (!Orvano.Wire.Mcp.McpResources.IsDatabaseName(name))
        {
            throw CliErrors.Usage($"{name} is not a database name.", "Use 1 to 32 lowercase letters, digits and underscores, starting with a letter, such as analytics.");
        }

        return name;
    }

    /// <summary>The API path of one database, <c>/v1/db/&lt;database&gt;</c>.</summary>
    public static string Base(string database) => "/v1/db/" + Uri.EscapeDataString(database);

    /// <summary>
    /// The migration folder of one database (spec 0094, AC-23): <c>orvano/migrations/</c> for <c>default</c>, and
    /// <c>orvano/migrations/&lt;database&gt;/</c> for any other.
    /// </summary>
    public static string FolderOf(ProjectRoot root, string database) =>
        database == "default" ? root.MigrationsFolder : Path.Combine(root.MigrationsFolder, database);

    /// <summary>Every applied migration of one database, every page.</summary>
    public static async Task<IReadOnlyList<MigrationBody>> ListAppliedAsync(ApiClient api, ProjectRef project, string database, CancellationToken cancellationToken)
    {
        var all = new List<MigrationBody>();
        string? cursor = null;
        do
        {
            var path = cursor is null
                ? $"{Base(database)}/migrations?status=applied&limit=200"
                : $"{Base(database)}/migrations?status=applied&limit=200&cursor={Uri.EscapeDataString(cursor)}";
            var page = await api.GetAsync(path, CliJsonContext.Default.MigrationPage, cancellationToken, InProject(project)).ConfigureAwait(false);
            all.AddRange(page.Data);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    public static async Task<long> SchemaVersionAsync(ApiClient api, ProjectRef project, string database, CancellationToken cancellationToken) =>
        (await api.GetAsync(Base(database) + "/schema", CliJsonContext.Default.SchemaBody, cancellationToken, InProject(project)).ConfigureAwait(false)).Version;

    public static CallOptions InProject(ProjectRef project) => new() { Project = project.Id };

    /// <summary>A <c>404</c> <c>project.not_found</c> for the project in use becomes <c>cli.project_not_found</c> (AC-14).</summary>
    public static async Task InProjectAsync(ProjectRef project, Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code == "project.not_found")
        {
            throw CliErrors.ProjectNotFound(project.Name is null ? project.Id : $"{project.Name} ({project.Id})", e.RequestId);
        }
    }
}
