using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Sets <c>orvano.project_id</c> for the transaction whenever EF Core starts or attaches one and the scope's
/// <see cref="ITenantContext"/> names a project. With <c>AutoTransactionBehavior.Always</c>, every <c>SaveChanges</c>
/// opens a transaction, so a single row write is walled like any other.
/// </summary>
internal sealed class ProjectWallInterceptor(ITenantContext tenant) : DbTransactionInterceptor
{
    private const string Sql = "SELECT set_config('orvano.project_id', $1, true)";

    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        Apply(connection, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override DbTransaction TransactionUsed(DbConnection connection, TransactionEventData eventData, DbTransaction result)
    {
        Apply(connection, result);
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private void Apply(DbConnection connection, DbTransaction transaction)
    {
        if (tenant.ProjectId is { } project)
        {
            using var command = CreateCommand(connection, transaction, project.Value);
            command.ExecuteNonQuery();
        }
    }

    private async Task ApplyAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (tenant.ProjectId is { } project)
        {
            await using var command = CreateCommand(connection, transaction, project.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static NpgsqlCommand CreateCommand(DbConnection connection, DbTransaction transaction, Guid project)
    {
        var command = new NpgsqlCommand(Sql, (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = project.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        return command;
    }
}
