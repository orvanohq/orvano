using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Functions;

/// <summary>
/// Answers <see cref="IFunctionDirectory"/> (spec 0083, AC-2): a project's function by name, and the names of functions by
/// ID, each read under the project wall on its own connection.
/// </summary>
internal sealed class FunctionDirectory(NpgsqlDataSource database) : IFunctionDirectory
{
    public async Task<FunctionId?> FindAsync(ProjectId project, string name, CancellationToken cancellationToken)
    {
        if (!FunctionName.IsValid(name))
        {
            return null;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await using var command = FunctionsSql.Command("SELECT id FROM functions.functions WHERE project_id = $1 AND name = $2", connection, transaction,
            FunctionsSql.Uuid(project.Value), FunctionsSql.Text(name));
        var id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id is Guid value ? FunctionId.From(value) : null;
    }

    public async Task<IReadOnlyDictionary<FunctionId, string>> NamesAsync(ProjectId project, IReadOnlyCollection<FunctionId> ids, CancellationToken cancellationToken)
    {
        var names = new Dictionary<FunctionId, string>();
        if (ids.Count == 0)
        {
            return names;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await using (var command = FunctionsSql.Command("SELECT id, name FROM functions.functions WHERE project_id = $1 AND id = ANY($2)", connection,
            transaction, FunctionsSql.Uuid(project.Value), new NpgsqlParameter { Value = ids.Select(i => i.Value).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid }))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                names[FunctionId.From(reader.GetGuid(0))] = reader.GetString(1);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return names;
    }
}
