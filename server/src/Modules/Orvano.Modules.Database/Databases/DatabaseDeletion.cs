using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>What a database delete found under its locks: the database, or the problem that stopped it.</summary>
internal sealed record DatabaseDeleteOutcome(DatabaseRecord? Deleted, ProblemResult? Refusal, string? VoidReason)
{
    public static DatabaseDeleteOutcome Done(DatabaseRecord deleted) => new(deleted, null, null);

    public static DatabaseDeleteOutcome Refused(ProblemResult refusal) => new(null, refusal, null);
}

/// <summary>
/// The one delete core of a database (spec 0094, AC-7 and AC-8): the <c>DELETE</c> endpoints and the
/// <c>database_delete</c> approval target both run it, inside one transaction on the owner login the caller opens and
/// commits. It takes the locks in the spec's order (the project's database lock, the database row, then its schema
/// document row with <c>NOWAIT</c>) under <c>Database:Databases:DeleteLockTimeout</c>, drops the SQL login then the
/// schema, deletes the <c>db_meta</c> rows (which ride on <c>database.deleted</c>), and writes the event and its audit row.
/// </summary>
internal sealed class DatabaseDeletion(IOutboxWriter outbox, IAuditWriter audit, IOptions<DatabaseModuleOptions> options, TimeProvider time)
{
    /// <summary>
    /// Deletes the database named <paramref name="name"/>. With an <paramref name="approval"/>, the stored database must
    /// still hash to its digest, or the answer voids it (<c>target_changed</c>). Busy locks answer <c>db.database_busy</c>,
    /// an apply in progress <c>db.apply_in_progress</c>; the caller rolls back on any refusal.
    /// </summary>
    public async Task<DatabaseDeleteOutcome> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        OrganizationId? organizationId, string name, (ApprovalId Id, byte[] Digest)? approval, CancellationToken cancellationToken)
    {
        var timeout = (long)options.Value.Databases.DeleteLockTimeout.TotalMilliseconds;
        try
        {
            await ExecuteAsync(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"SET LOCAL lock_timeout = '{timeout}ms'"), cancellationToken)
                .ConfigureAwait(false);
            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await DatabaseStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var record = await DatabaseStore.FindAsync(connection, transaction, projectId, name, forUpdate: true, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return DatabaseDeleteOutcome.Refused(DatabaseErrors.DatabaseNotFound.Problem($"This project has no database {name}."));
            }

            StoredSchema schema;
            try
            {
                schema = await SchemaStore.LockAsync(connection, transaction, projectId, record.Id, time.GetUtcNow(), cancellationToken, noWait: true).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return DatabaseDeleteOutcome.Refused(DatabaseErrors.ApplyInProgress.Problem($"A migration of {name} is being applied, so it was not deleted.")
                    .WithHeader("Retry-After", "5"));
            }

            if (approval is { } binding && !ApprovalDigests.Matches(Digest(record.Id, record.Name, schema.Version), binding.Digest))
            {
                return new DatabaseDeleteOutcome(null,
                    DatabaseErrors.DatabaseBusy.Problem($"The schema of {name} changed since the delete was asked for, so it was not deleted."),
                    ApprovalVoidReasons.TargetChanged);
            }

            var tables = schema.Document.Tables.Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
            await DatabaseSchemas.DropAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);
            await MigrationStore.DeleteDatabaseAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);
            await SchemaStore.DeleteDatabaseAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);
            await DatabaseStore.DeleteAsync(connection, transaction, projectId, record.Id, cancellationToken).ConfigureAwait(false);

            var now = time.GetUtcNow();
            await outbox.WriteAsync(connection, transaction, DatabaseDeleted.Definition, organizationId, projectId, null,
                new DatabaseDeleted(record.Id, record.Name, record.Type, tables, approval?.Id), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(DatabaseDeleted.Type, "database", record.Id.ToString(),
                AuditDiff.Of(approval is { } ran
                    ? [("id", record.Id.ToString()), ("name", record.Name), ("type", record.Type), ("tables", tables), ("approval_id", ran.Id.ToString())]
                    : [("id", record.Id.ToString()), ("name", record.Name), ("type", record.Type), ("tables", tables)], null), organizationId, projectId, now),
                cancellationToken).ConfigureAwait(false);
            return DatabaseDeleteOutcome.Done(record);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            return DatabaseDeleteOutcome.Refused(DatabaseErrors.DatabaseBusy.Problem(
                $"Another request held {name} longer than {options.Value.Databases.DeleteLockTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds, so nothing changed.")
                .WithHeader("Retry-After", "5"));
        }
    }

    /// <summary>The digest a <c>database_delete</c> approval binds (spec 0094, AC-8): the database, its name and its schema version.</summary>
    public static byte[] Digest(DatabaseId id, string name, int version) =>
        ApprovalDigests.OfDelete(ApprovalKinds.DatabaseDelete, id.ToString(), name, version);

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
