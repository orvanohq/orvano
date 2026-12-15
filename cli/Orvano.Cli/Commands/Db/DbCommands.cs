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

    /// <summary>Every applied migration of the project, every page.</summary>
    public static async Task<IReadOnlyList<MigrationBody>> ListAppliedAsync(ApiClient api, ProjectRef project, CancellationToken cancellationToken)
    {
        var all = new List<MigrationBody>();
        string? cursor = null;
        do
        {
            var path = cursor is null
                ? "/v1/db/migrations?status=applied&limit=200"
                : $"/v1/db/migrations?status=applied&limit=200&cursor={Uri.EscapeDataString(cursor)}";
            var page = await api.GetAsync(path, CliJsonContext.Default.MigrationPage, cancellationToken, InProject(project)).ConfigureAwait(false);
            all.AddRange(page.Data);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return all;
    }

    public static async Task<long> SchemaVersionAsync(ApiClient api, ProjectRef project, CancellationToken cancellationToken) =>
        (await api.GetAsync("/v1/db/schema", CliJsonContext.Default.SchemaBody, cancellationToken, InProject(project)).ConfigureAwait(false)).Version;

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
