using Npgsql;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// Resolves a database name from a path to its ID (spec 0094, AC-11), per request and with no cache, so a delete takes
/// effect on the next request. <c>default</c> needs no read; another name takes one indexed read of
/// <c>db_meta.databases</c> on the app login under the project wall, after the name grammar is checked.
/// </summary>
internal sealed class DatabaseDirectory(NpgsqlDataSource database)
{
    private const string Find = "SELECT id FROM db_meta.databases WHERE project_id = $1 AND name = $2";

    /// <summary>The database, or <c>404</c> <c>db.database_not_found</c> for a name the project lacks or a bad name.</summary>
    public async Task<TargetDatabase> ResolveAsync(ProjectId project, string name, CancellationToken cancellationToken) =>
        await FindAsync(project, name, cancellationToken).ConfigureAwait(false) ?? throw NotFound(name);

    /// <summary>The database, or <see langword="null"/> for a name the project lacks or a bad name.</summary>
    public async Task<TargetDatabase?> FindAsync(ProjectId project, string name, CancellationToken cancellationToken)
    {
        if (name == DatabaseNames.Default)
        {
            return TargetDatabase.DefaultOf(project);
        }

        if (!DatabaseNames.IsName(name) || DatabaseNames.IsReserved(name))
        {
            return null;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(Find, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(project.Value));
        command.Parameters.Add(DbMetaSql.Text(name));
        var found = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found is Guid id ? new TargetDatabase(project, DatabaseId.From(id), name) : null;
    }

    /// <summary>
    /// Whether <paramref name="target"/> was deleted since its name was resolved, for a request whose own work failed or
    /// came back empty: <c>default</c> never is, another database takes one more read.
    /// </summary>
    public async Task<bool> IsGoneAsync(TargetDatabase target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return (await FindAsync(target.Project, target.Name, cancellationToken).ConfigureAwait(false))?.Id != target.Id;
    }

    /// <summary>The name of a stored database by ID, inside the caller's transaction (the wall already set), or null when gone.</summary>
    public static async Task<string?> NameOfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId id, CancellationToken cancellationToken)
    {
        if (id.IsDefaultOf(project))
        {
            return DatabaseNames.Default;
        }

        await using var command = new NpgsqlCommand("SELECT name FROM db_meta.databases WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(project.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>The <c>404</c> answer for a database name the project lacks.</summary>
    public static ApiException NotFound(string name) =>
        new(DatabaseErrors.DatabaseNotFound, DatabaseNames.IsName(name) ? $"This project has no database {name}." : "This project has no database with that name.");
}
