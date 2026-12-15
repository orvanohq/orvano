using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The owner login reads and changes a backup or an instance restore needs (spec 0092): the platform's newest migration
/// per schema for a backup's manifest. The owner login is on an allow list (spec 0005), so these stay here instead of
/// in the Backups module.
/// </summary>
public sealed class BackupDatabase
{
    private readonly OwnerDataSource _owner;
    private readonly DatabaseSchemaRegistry _registry;

    internal BackupDatabase(OwnerDataSource owner, DatabaseSchemaRegistry registry)
    {
        _owner = owner;
        _registry = registry;
    }

    /// <summary>Every platform schema's newest applied migration, by schema name, in registration order.</summary>
    public async Task<IReadOnlyList<KeyValuePair<string, string>>> NewestMigrationsAsync(CancellationToken cancellationToken)
    {
        var newest = new List<KeyValuePair<string, string>>();
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var registration in _registry.Registrations)
        {
            var table = $"{ProjectWall.QuoteIdentifier(registration.Schema)}.{ProjectWall.QuoteIdentifier(OrvanoDbContextOptions.HistoryTable)}";
            await using var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection);
            exists.Parameters.Add(new NpgsqlParameter { Value = table, NpgsqlDbType = NpgsqlDbType.Text });
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                continue;
            }

            await using var command = new NpgsqlCommand($"SELECT max(migration_id) FROM {table}", connection);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string id)
            {
                newest.Add(new(registration.Schema, id));
            }
        }

        return newest;
    }
}
