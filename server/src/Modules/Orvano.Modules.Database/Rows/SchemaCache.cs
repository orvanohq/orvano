using System.Collections.Concurrent;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// The parsed schema of each database the Rows API served lately (spec 0032, "Data model"; keyed by project and
/// database, spec 0094, AC-13). Every request reads the
/// schema version inside its own transaction and parses the document only when the version moved, so a column a
/// migration added is usable on the very next request. At most <see cref="MaxProjects"/> entries; the least recently
/// used goes first, which is safe because an entry never changes. A read that finds no row (a database deleted here or
/// in another process) drops the entry.
/// </summary>
internal sealed class SchemaCache
{
    public const int MaxProjects = 1_000;

    // The document only when the version differs from the one the caller holds: one round trip either way.
    private const string Sql = "SELECT version, CASE WHEN version <> $2 THEN document::text END FROM db_meta.schemas WHERE project_id = $1 AND database_id = $3";

    private readonly ConcurrentDictionary<(ProjectId, DatabaseId), Entry> _entries = new();
    private long _tick;

    public int Count => _entries.Count;

    /// <summary>
    /// Reads the version in <paramref name="transaction"/> (as the platform, under the project wall) and answers the schema
    /// of that version. Only <c>default</c> can lack a row, so another database without one was deleted after its name was
    /// resolved: <c>404</c> <c>db.database_not_found</c> (spec 0094, AC-11).
    /// </summary>
    public async Task<RowSchema> ReadAsync(TenantTransaction transaction, TargetDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(database);
        var project = database.Project;
        var key = (project, database.Id);
        var cached = _entries.TryGetValue(key, out var entry) ? entry : null;
        var known = cached?.Schema.Version ?? -1;

        int? version = null;
        string? document = null;
        await transaction.RunAsPlatformAsync(async (connection, platform) =>
        {
            await using var command = new NpgsqlCommand(Sql, connection, platform);
            command.Parameters.Add(DbMetaSql.Uuid(project.Value));
            command.Parameters.Add(DbMetaSql.Integer(known));
            command.Parameters.Add(DbMetaSql.Uuid(database.Id.Value));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                version = reader.GetInt32(0);
                document = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }, cancellationToken).ConfigureAwait(false);

        if (version is null)
        {
            _entries.TryRemove(key, out _);
            return database.IsDefault ? RowSchema.Empty : throw DatabaseDirectory.NotFound(database.Name);
        }

        if (version == 0)
        {
            return RowSchema.Empty;
        }

        if (cached is not null && version == known)
        {
            cached.Used = Interlocked.Increment(ref _tick);
            return cached.Schema;
        }

        var schema = new RowSchema(version.Value, SchemaDocument.FromJson(document ?? throw new InvalidOperationException("The schema document is missing.")));
        _entries[key] = new Entry(schema) { Used = Interlocked.Increment(ref _tick) };
        Trim();
        return schema;
    }

    private void Trim()
    {
        while (_entries.Count > MaxProjects)
        {
            var oldest = _entries.MinBy(pair => pair.Value.Used);
            _entries.TryRemove(oldest);
        }
    }

    private sealed class Entry(RowSchema schema)
    {
        public RowSchema Schema { get; } = schema;

        public long Used { get; set; }
    }
}
