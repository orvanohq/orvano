using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Persistence;

/// <summary>Small SQL helpers the site handlers and jobs share. Every value is a parameter.</summary>
internal static class SitesSql
{
    /// <summary>The project the tenant context names: set by the Projects <c>Identify</c> stage before any marked endpoint runs.</summary>
    public static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A sites endpoint ran with no project in the tenant context.");

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(SitesDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    /// <summary>Sets the project wall for the rest of the transaction (jobs; a request's transaction has it already).</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var wall = Command("SELECT set_config('orvano.project_id', $1, true)", connection, transaction, Text(projectId.Value.ToString()));
        await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The per project lock site creates take before they count (AC-2).</summary>
    public static Task LockCountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.sites.count:{projectId}", cancellationToken);

    /// <summary>The per project lock an upload's commit takes before it checks the stored byte and file row quota (AC-4).</summary>
    public static Task LockQuotaAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.sites.quota:{projectId}", cancellationToken);

    /// <summary>The per project lock every count and change of active Next.js builds takes (spec 0082, AC-2 and AC-3).</summary>
    public static Task LockBuildsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.sites.builds:{projectId}", cancellationToken);

    public static NpgsqlParameter Bool(bool value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Boolean };

    public static NpgsqlParameter LongOrNull(long? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint };

    public static NpgsqlParameter TimeOrNull(DateTimeOffset? value) =>
        new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return command;
    }

    public static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter UuidOrNull(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Json(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Jsonb };

    public static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    /// <summary>The per project lock domain adds take before they count (spec 0083, AC-2).</summary>
    public static Task LockDomainsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.sites.domains:{projectId}", cancellationToken);

    public static NpgsqlParameter Long(long value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bigint };

    public static NpgsqlParameter IntOrNull(int? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer };

    public static NpgsqlParameter Int(int value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Integer };

    public static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };

    public static bool IsUniqueViolation(PostgresException exception, string index) =>
        exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == index;

    public static Guid? GuidOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    public static string? TextOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction, Text(key));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
