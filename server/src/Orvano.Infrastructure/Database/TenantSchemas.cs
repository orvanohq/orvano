using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The statements that make, repair and find a project's database schemas (spec 0005, spec 0094 AC-5 and AC-20), shared
/// by the project provisioner (the <c>default</c> database, <c>prj_&lt;s&gt;</c>) and the Database module (every other
/// database, <c>prj_&lt;s&gt;_&lt;d&gt;</c>), so both grant a schema the same way. Each runs on an owner connection
/// inside the caller's transaction; every identifier comes from <see cref="ProjectSchema"/>.
/// </summary>
public static class TenantSchemas
{
    /// <summary>
    /// Creates one database's schema and grants it: the owner login holds the project's owner role with
    /// <c>INHERIT</c> (spec 0092: <c>pg_dump</c> reads every table through it), <c>PUBLIC</c> gets nothing, the owner
    /// role gets <c>USAGE, CREATE</c> and the api role only <c>USAGE</c>. The roles must exist.
    /// </summary>
    public static async Task CreateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, bool ifNotExists, CancellationToken cancellationToken)
    {
        var ownerRole = ProjectSchema.Quote(ProjectSchema.OwnerRole(project));
        var apiRole = ProjectSchema.Quote(ProjectSchema.ApiRole(project));
        var schema = ProjectSchema.Quote(ProjectSchema.SchemaName(project, database));
        await ExecuteAsync(connection, transaction, cancellationToken,
            $"GRANT {ownerRole} TO CURRENT_USER WITH INHERIT TRUE, SET TRUE",
            ifNotExists ? $"CREATE SCHEMA IF NOT EXISTS {schema}" : $"CREATE SCHEMA {schema}",
            $"REVOKE ALL ON SCHEMA {schema} FROM PUBLIC",
            $"GRANT USAGE, CREATE ON SCHEMA {schema} TO {ownerRole}",
            $"GRANT USAGE ON SCHEMA {schema} TO {apiRole}").ConfigureAwait(false);
    }

    /// <summary>Whether one database's schema exists.</summary>
    public static async Task<bool> ExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = $1", connection, transaction);
        command.Parameters.Add(Text(ProjectSchema.SchemaName(project, database)));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Drops one database's schema with everything in it (spec 0094, AC-7): its tables, indexes, sequences and helper
    /// functions. The caller drops the database's SQL login first.
    /// </summary>
    public static async Task DropAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, transaction, cancellationToken,
            $"DROP SCHEMA IF EXISTS {ProjectSchema.Quote(ProjectSchema.SchemaName(project, database))} CASCADE").ConfigureAwait(false);

    /// <summary>
    /// Every schema of the project in the catalog (<c>prj_&lt;s&gt;</c> and every <c>prj_&lt;s&gt;_&lt;d&gt;</c>), by
    /// <see cref="ProjectSchema.CatalogPattern"/>, sorted by name (spec 0094, AC-20 and AC-21).
    /// </summary>
    public static Task<IReadOnlyList<string>> FindSchemasAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProjectId project, CancellationToken cancellationToken) =>
        FindAsync(connection, transaction, "SELECT nspname FROM pg_catalog.pg_namespace WHERE nspname ~ $1 ORDER BY nspname", project, cancellationToken);

    /// <summary>Every SQL console login of the project in the catalog, one per database, sorted by name.</summary>
    public static async Task<IReadOnlyList<string>> FindSqlLoginsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProjectId project, CancellationToken cancellationToken)
    {
        var roles = await FindAsync(connection, transaction, "SELECT rolname FROM pg_catalog.pg_roles WHERE rolname ~ $1 ORDER BY rolname", project, cancellationToken).ConfigureAwait(false);
        return [.. roles.Where(role => role.EndsWith("_sql", StringComparison.Ordinal))];
    }

    /// <summary>
    /// Gives every table and every sequence that belongs to no table in one database's schema back to the project's
    /// <c>owner</c> role (spec 0005, the repair).
    /// </summary>
    public static async Task RepairOwnershipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        // Tables first (their owned sequences follow them), then sequences that belong to no table.
        const string Find = """
            SELECT c.relname, c.relkind
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1
              AND c.relowner <> (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = $2)
              AND (c.relkind IN ('r', 'p')
                   OR (c.relkind = 'S' AND NOT EXISTS (
                         SELECT 1 FROM pg_catalog.pg_depend d
                         WHERE d.objid = c.oid AND d.classid = 'pg_catalog.pg_class'::regclass AND d.deptype IN ('a', 'i'))))
            ORDER BY c.relkind DESC, c.relname
            """;

        ArgumentNullException.ThrowIfNull(connection);
        var schema = ProjectSchema.SchemaName(project, database);
        var ownerRole = ProjectSchema.OwnerRole(project);
        var targets = new List<(string Name, char Kind)>();
        await using (var find = new NpgsqlCommand(Find, connection, transaction))
        {
            find.Parameters.Add(Text(schema));
            find.Parameters.Add(Text(ownerRole));
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                targets.Add((reader.GetString(0), reader.GetChar(1)));
            }
        }

        foreach (var (name, kind) in targets)
        {
            var target = $"{ProjectSchema.Quote(schema)}.{ProjectWall.QuoteIdentifier(name)}";
            var statement = kind == 'S' ? "ALTER SEQUENCE" : "ALTER TABLE";
            await ExecuteAsync(connection, transaction, cancellationToken, $"{statement} {target} OWNER TO {ProjectSchema.Quote(ownerRole)}").ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<string>> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, ProjectId project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var found = new List<string>();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(Text(ProjectSchema.CatalogPattern(project)));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (ProjectSchema.IsProjectName(name))
            {
                found.Add(name);
            }
        }

        return found;
    }

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken, params string[] statements)
    {
        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
