using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Schema;

/// <summary>Answers <see cref="ISchemaOverview"/> from the stored schema documents of every database, under the project wall (spec 0035, spec 0094).</summary>
internal sealed class SchemaOverview(NpgsqlDataSource database) : ISchemaOverview
{
    public async Task<IReadOnlyList<DatabaseSummary>> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var databases = new List<(DatabaseId Id, string Name, string Type)> { (DatabaseId.DefaultOf(projectId), DatabaseNames.Default, DatabaseTypes.Postgres) };
        databases.AddRange((await DatabaseStore.AllAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false)).Select(d => (d.Id, d.Name, d.Type)));
        var summaries = new List<DatabaseSummary>(databases.Count);
        foreach (var (id, name, type) in databases)
        {
            var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, id, cancellationToken).ConfigureAwait(false);
            summaries.Add(new DatabaseSummary(id, name, type, schema.Version, schema.UpdatedAt, [.. schema.Document.Tables.Select(table => new TableSummary(
                table.Name, [.. table.Columns.Select(c => c.Name)], table.Rules.Read, table.Rules.Create, table.Rules.Update, table.Rules.Delete,
                [.. table.Columns.Select(Field)]))]));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return summaries;
    }

    // A system column is named by itself (id, owner_id, created_at, updated_at), so a reader never mistakes the owner
    // column for a plain uuid (spec 0042).
    private static ColumnSummary Field(ColumnModel column) =>
        new(column.Name, column.System ? column.Name : column.Type.ToName(), column.Required, column.Values ?? []);
}
