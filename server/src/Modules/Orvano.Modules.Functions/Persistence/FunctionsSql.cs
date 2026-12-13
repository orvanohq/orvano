using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Persistence;

/// <summary>Small SQL helpers the function handlers and jobs share. Every value is a parameter.</summary>
internal static class FunctionsSql
{
    /// <summary>The project the tenant context names: set by the Projects <c>Identify</c> stage before any marked endpoint runs.</summary>
    public static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A functions endpoint ran with no project in the tenant context.");

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(FunctionsDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());

    /// <summary>Sets the project wall for the rest of the transaction (jobs; a request's transaction has it already).</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var wall = Command("SELECT set_config('orvano.project_id', $1, true)", connection, transaction, Text(projectId.Value.ToString()));
        await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The per project lock function creates take before they count (spec 0055, AC-5).</summary>
    public static Task LockFunctionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.functions:{projectId}", cancellationToken);

    /// <summary>The per project lock build creates and the job's start take before they count (spec 0055, AC-6 and AC-7).</summary>
    public static Task LockBuildsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.function_builds:{projectId}", cancellationToken);

    /// <summary>The per project lock trigger creates take before they count (spec 0064, AC-3).</summary>
    public static Task LockTriggersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, $"orvano.functions.triggers:{projectId}", cancellationToken);

    public static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return command;
    }

    public static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Time(DateTimeOffset? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter Long(long? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint };

    public static NpgsqlParameter Int(int value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Integer };

    public static NpgsqlParameter Bool(bool value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Boolean };

    public static NpgsqlParameter TextArray(string[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    public static bool IsUniqueViolation(PostgresException exception, string index) =>
        exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == index;

    public static DateTimeOffset? TimeOrNull(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    public static string? TextOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static long? LongOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction, Text(key));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
