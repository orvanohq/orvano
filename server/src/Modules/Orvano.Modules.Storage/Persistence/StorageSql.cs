using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Persistence;

/// <summary>Small SQL helpers the storage handlers and jobs share.</summary>
internal static class StorageSql
{
    public const string BucketNameIndex = "ux_buckets_project_id_name";

    /// <summary>The project the tenant context names: set by the Projects <c>Identify</c> stage before any marked endpoint runs.</summary>
    public static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A storage endpoint ran with no project in the tenant context.");

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(StorageDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    /// <summary>
    /// Begins a transaction for a file action with the project wall set from the caller's project, which a guest has
    /// and the tenant context does not. With <paramref name="oneSnapshot"/> every read in it sees the same rows.
    /// </summary>
    public static async Task<IDbContextTransaction> BeginAsync(StorageDbContext db, ICallerDatabase callers, CancellationToken cancellationToken, bool oneSnapshot = false)
    {
        var transaction = await db.Database.BeginTransactionAsync(oneSnapshot ? IsolationLevel.RepeatableRead : IsolationLevel.Unspecified, cancellationToken)
            .ConfigureAwait(false);
        var (connection, raw) = Raw(db, transaction);
        await UseProjectAsync(connection, raw, callers.Project, cancellationToken).ConfigureAwait(false);
        return transaction;
    }

    /// <summary>Sets the project wall for the rest of the transaction.</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction);
        wall.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The per project lock bucket creates take before they count (spec 0041, AC-2).</summary>
    public static async Task LockBucketsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.storage.buckets:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The per project lock a resumable upload create takes before it counts the open uploads (spec 0045, AC-14).</summary>
    public static async Task LockUploadsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.storage.uploads:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static bool IsUniqueViolation(DbUpdateException exception, string index) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres && postgres.ConstraintName == index;
}
