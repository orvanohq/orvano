using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Functions;

/// <summary>
/// Answers <see cref="IFunctionStanding"/> (spec 0062, AC-7): a function stands while its row exists. A send a function made
/// is dispatched later only if the function was not deleted since.
/// </summary>
internal sealed class FunctionStanding(NpgsqlDataSource database) : IFunctionStanding
{
    public async Task<bool> ExistsAsync(ProjectId project, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await FunctionsSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await using var command = FunctionsSql.Command("SELECT EXISTS (SELECT 1 FROM functions.functions WHERE id = $1 AND project_id = $2)", connection,
            transaction, FunctionsSql.Uuid(functionId.Value), FunctionsSql.Uuid(project.Value));
        var exists = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return exists;
    }
}
