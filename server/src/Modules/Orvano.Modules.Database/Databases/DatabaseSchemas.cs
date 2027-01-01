using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// The owner login DDL of a database other than <c>default</c> (spec 0094, AC-5 and AC-7): its schema
/// <c>prj_&lt;s&gt;_&lt;d&gt;</c> through the same <see cref="TenantSchemas"/> statements <c>ProjectProvisioner</c> uses, and
/// its SQL console login (spec 0039, AC-17). With <c>ProjectProvisioner</c> the only code that creates or drops a tenant
/// schema; every statement runs in the caller's transaction on the owner login, so a failure leaves nothing.
/// </summary>
internal sealed partial class DatabaseSchemas(OwnerDataSource owner, ProjectSqlLogin sqlLogin, ILogger<DatabaseSchemas> logger) : Orvano.Contracts.IDatabaseRepair
{
    /// <summary>A connection on the owner login, for the one transaction of a create.</summary>
    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) => owner.OpenConnectionAsync(cancellationToken);

    /// <summary>A connection on the owner login, for the one transaction of a delete, which waits this long for each lock.</summary>
    public Task<NpgsqlConnection> OpenAsync(TimeSpan lockTimeout, CancellationToken cancellationToken) => owner.OpenConnectionAsync(lockTimeout, cancellationToken);

    /// <summary>Creates the schema with its grants, then the database's SQL console login with its grants and settings.</summary>
    public async Task CreateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        if (database.IsDefaultOf(project))
        {
            throw new InvalidOperationException("The default database's schema is the project's own; the provisioner makes it.");
        }

        await TenantSchemas.CreateAsync(connection, transaction, project, database, ifNotExists: false, cancellationToken).ConfigureAwait(false);
        await sqlLogin.EnsureRoleAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Drops the database's SQL console login first, then its schema with every table in it (AC-7).</summary>
    public static async Task DropAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        if (database.IsDefaultOf(project))
        {
            throw new InvalidOperationException("The default database is never dropped.");
        }

        await ProjectSqlLogin.DropRoleAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
        await TenantSchemas.DropAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The module's startup task (spec 0094, AC-20), after the Projects module's repair of each project's roles and
    /// default database: for every stored database, one owner transaction each, makes its schema when missing (a
    /// warning names it, since its tables are gone), its grants, the owner of its tables, its SQL console login and its
    /// console policy, by the same steps. Safe to repeat; writes no event.
    /// </summary>
    public async Task RepairAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var databases = new List<(ProjectId Project, DatabaseId Database)>();
        await using (var command = new NpgsqlCommand("SELECT project_id, id FROM db_meta.databases ORDER BY project_id, id", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                databases.Add((ProjectId.From(reader.GetGuid(0)), DatabaseId.From(reader.GetGuid(1))));
            }
        }

        foreach (var (project, database) in databases)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await TenantSchemas.ExistsAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false))
            {
                LogSchemaMissing(logger, database, project);
            }

            await TenantSchemas.CreateAsync(connection, transaction, project, database, ifNotExists: true, cancellationToken).ConfigureAwait(false);
            await TenantSchemas.RepairOwnershipAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
            await sqlLogin.EnsureRoleAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
            await ProjectSqlLogin.EnsureTablesAsOwnerAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LogRepaired(logger, databases.Count);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The schema of database {DatabaseId} in project {ProjectId} was missing and was made again, empty")]
    private static partial void LogSchemaMissing(ILogger logger, DatabaseId databaseId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Repaired the schemas and SQL logins of {Count} databases")]
    private static partial void LogRepaired(ILogger logger, int count);
}
