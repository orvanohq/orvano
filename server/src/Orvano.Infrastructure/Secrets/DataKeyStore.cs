using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Secrets;

/// <summary>A data key read from its row and unwrapped. <see cref="Key"/> is a pinned array the caller zeroes.</summary>
internal sealed record LoadedDataKey(Guid Id, SecretScope Scope, byte[] Key);

/// <summary>
/// Reads <c>core.data_keys</c> as the app login, each read on a new connection, and unwraps rows (spec 0009,
/// "Unwrapping a row"). Only the <c>Secrets</c> folder names the table (<c>SecretsAllowListTests</c>).
/// </summary>
internal sealed partial class DataKeyStore(NpgsqlDataSource database, MasterKeyring ring, ILogger<DataKeyStore> logger)
{
    // Two statements, not one with IS NOT DISTINCT FROM: Postgres cannot use ux_data_keys_project_id for that operator,
    // so a single query would read the whole table on every cache miss.
    public const string ByProject = "SELECT id, wrapped_key, master_key_id FROM core.data_keys WHERE project_id = $1";

    public const string ByInstance = "SELECT id, wrapped_key, master_key_id FROM core.data_keys WHERE project_id IS NULL";

    public const string ById = "SELECT project_id, wrapped_key, master_key_id FROM core.data_keys WHERE id = $1";

    public const string Insert = """
        INSERT INTO core.data_keys (id, project_id, wrapped_key, master_key_id, created_at)
        VALUES ($1, $2, $3, $4, $5)
        ON CONFLICT DO NOTHING
        """;

    public const string CountByMasterKey = "SELECT master_key_id, count(*) FROM core.data_keys GROUP BY master_key_id";

    public const string CountStale = "SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1";

    public NpgsqlDataSource Database => database;

    /// <summary>The scope's key, or <see langword="null"/> when it has none.</summary>
    public async Task<LoadedDataKey?> FindByScopeAsync(SecretScope scope, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await FindByScopeAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LoadedDataKey?> FindByScopeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, SecretScope scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(scope.ProjectId is null ? ByInstance : ByProject, connection, transaction);
        if (scope.ProjectId is { } project)
        {
            command.Parameters.Add(Uuid(project.Value));
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var id = reader.GetGuid(0);
        var wrapped = (byte[])reader.GetValue(1);
        var masterKeyId = reader.GetString(2);
        return new LoadedDataKey(id, scope, Unwrap(masterKeyId, id, scope, wrapped));
    }

    /// <summary>The key with this ID, or <see langword="null"/> when no row has it.</summary>
    public async Task<LoadedDataKey?> FindByIdAsync(Guid dataKeyId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(ById, connection);
        command.Parameters.Add(Uuid(dataKeyId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var scope = SecretScope.FromProjectColumn(reader.IsDBNull(0) ? null : reader.GetGuid(0));
        var wrapped = (byte[])reader.GetValue(1);
        var masterKeyId = reader.GetString(2);
        return new LoadedDataKey(dataKeyId, scope, Unwrap(masterKeyId, dataKeyId, scope, wrapped));
    }

    /// <summary>Data key counts per master key ID.</summary>
    public static async Task<Dictionary<string, long>> CountByMasterKeyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand(CountByMasterKey, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[reader.GetString(0)] = reader.GetInt64(1);
        }

        return counts;
    }

    /// <summary>How many data keys are not wrapped by the current master key.</summary>
    public async Task<long> CountStaleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountStale, connection);
        command.Parameters.Add(Text(ring.CurrentId));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <summary>The data keys not wrapped by the current master key, and how many of them are not in <paramref name="except"/>.</summary>
    public async Task<(long All, long Others)> CountStaleAsync(NpgsqlConnection connection, IReadOnlyCollection<Guid> except, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*), count(*) FILTER (WHERE id <> ALL($2)) FROM core.data_keys WHERE master_key_id <> $1", connection);
        command.Parameters.Add(Text(ring.CurrentId));
        command.Parameters.Add(new NpgsqlParameter { Value = except.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>
    /// Unwraps a row, logging a missing master key or a changed row at <c>Error</c>. Throws
    /// <see cref="SecretProtectionException"/>.
    /// </summary>
    public byte[] Unwrap(string masterKeyId, Guid dataKeyId, SecretScope scope, byte[] wrapped)
    {
        try
        {
            return ring.Unwrap(masterKeyId, dataKeyId, scope, wrapped);
        }
        catch (SecretProtectionException exception) when (exception.Reason == SecretFailure.MasterKeyMissing)
        {
            LogMasterKeyMissing(logger, dataKeyId, masterKeyId);
            throw;
        }
        catch (SecretProtectionException exception) when (exception.Reason == SecretFailure.AuthenticationFailed)
        {
            LogChanged(logger, dataKeyId);
            throw;
        }
    }

    public static NpgsqlParameter Uuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Bytes(byte[] value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Bytea };

    [LoggerMessage(Level = LogLevel.Error, Message = "Data key {DataKeyId} is wrapped by master key {MasterKeyId}, which this process does not have")]
    private static partial void LogMasterKeyMissing(ILogger logger, Guid dataKeyId, string masterKeyId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Data key {DataKeyId} failed to unwrap: the row was changed")]
    private static partial void LogChanged(ILogger logger, Guid dataKeyId);
}
