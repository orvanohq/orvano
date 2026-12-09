using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Schema;

/// <summary>Answers <see cref="ISchemaOverview"/> from the stored schema document, under the project wall (spec 0035).</summary>
internal sealed class SchemaOverview(NpgsqlDataSource database) : ISchemaOverview
{
    public async Task<SchemaSummary> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new SchemaSummary(schema.Version, schema.UpdatedAt, [.. schema.Document.Tables.Select(table => new TableSummary(
            table.Name, [.. table.Columns.Select(c => c.Name)], table.Rules.Read, table.Rules.Create, table.Rules.Update, table.Rules.Delete))]);
    }
}
