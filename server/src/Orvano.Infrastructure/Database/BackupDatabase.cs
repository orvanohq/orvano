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
    private readonly AppLoginEnsurer _appLogin;
    private readonly PgTools _tools;
    private readonly NpgsqlDataSource _app;

    internal BackupDatabase(OwnerDataSource owner, DatabaseSchemaRegistry registry, AppLoginEnsurer appLogin, PgTools tools, NpgsqlDataSource app)
    {
        _owner = owner;
        _app = app;
        _registry = registry;
        _appLogin = appLogin;
        _tools = tools;
    }

    /// <summary>The name of Orvano's database.</summary>
    public string DatabaseName => _owner.Logins.Database;

    /// <summary>Whether Orvano's database holds no table outside the system schemas (<c>--into-empty</c>).</summary>
    public async Task<bool> IsEmptyAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
                  AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_%')
            """, connection);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>
    /// Drops and creates Orvano's database, connected to <paramref name="maintenanceDatabase"/> with the owner login
    /// (spec 0092, AC-15 step 2). Throws <see cref="RestorePrivilegesException"/> when the login may not, with nothing
    /// changed. The new database keeps the encoding and locale of the old one. Clears every pool, whose connections the drop
    /// ended.
    /// </summary>
    public async Task RecreateAsync(string maintenanceDatabase, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(maintenanceDatabase);
        var builder = new NpgsqlConnectionStringBuilder(_owner.Logins.OwnerConnectionString) { Database = maintenanceDatabase, Pooling = false };
        var name = ProjectWall.QuoteIdentifier(_owner.Logins.Database);
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var check = new NpgsqlCommand("""
            SELECT rolsuper OR rolcreatedb FROM pg_catalog.pg_roles WHERE rolname = current_user
            """, connection))
        {
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                throw new RestorePrivilegesException($"The database login {_owner.Logins.OwnerUser} may not create databases, so it cannot drop and create {_owner.Logins.Database}.");
            }
        }

        var settings = await LocaleAsync(connection, _owner.Logins.Database, cancellationToken).ConfigureAwait(false);

        // No command timeout: a stop after the drop would leave no database, and the time both take grows with its size.
        try
        {
            await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", connection) { CommandTimeout = 0 })
            {
                await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // From template0: a table or schema an operator keeps in template1 would meet its own copy in the dump.
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE template0 {settings}", connection) { CommandTimeout = 0 };
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new RestorePrivilegesException($"The database login {_owner.Logins.OwnerUser} may not drop {_owner.Logins.Database} ({exception.MessageText}). It needs CREATEDB, ownership of the database and pg_signal_backend.");
        }
        finally
        {
            // Every pooled connection, owner and app login alike, died with the old database.
            _owner.ClearPool();
            _app.Clear();
            NpgsqlConnection.ClearAllPools();
        }
    }

    /// <summary>
    /// The encoding and locale options that make a database like <paramref name="database"/>, or like <c>template1</c> (what
    /// CREATE DATABASE copies by itself) when it is gone: <c>template0</c> may have others, where an operator made theirs by hand.
    /// </summary>
    private static async Task<string> LocaleAsync(NpgsqlConnection connection, string database, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT format('ENCODING %L LC_COLLATE %L LC_CTYPE %L', pg_catalog.pg_encoding_to_char(encoding), datcollate, datctype)
                || CASE datlocprovider
                     WHEN 'i' THEN format(' LOCALE_PROVIDER icu ICU_LOCALE %L', datlocale)
                       || CASE WHEN daticurules IS NULL THEN '' ELSE format(' ICU_RULES %L', daticurules) END
                     WHEN 'b' THEN format(' LOCALE_PROVIDER builtin BUILTIN_LOCALE %L', datlocale)
                     ELSE ' LOCALE_PROVIDER libc'
                   END
            FROM pg_catalog.pg_database WHERE datname IN ($1, 'template1') ORDER BY datname = $1 DESC LIMIT 1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = database, NpgsqlDbType = NpgsqlDbType.Text });
        return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>Makes the app login right again (spec 0092, AC-15 step 3), the same code startup runs.</summary>
    public async Task EnsureAppLoginAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await _appLogin.EnsureAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores a <c>pg_dump</c> custom format dump, which <paramref name="writeDump"/> writes to <c>pg_restore</c>'s
    /// standard input, into Orvano's database in one transaction that stops at the first error (spec 0092, AC-15 step 4).
    /// Objects are owned by the owner login; the projects' repair gives their tables back to their roles. Answers
    /// <c>pg_restore</c>'s exit code.
    /// </summary>
    public Task<int> RestoreDumpAsync(string toolsPath, Func<Stream, CancellationToken, Task> writeDump, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writeDump);
        return _tools.RunAsync(toolsPath, "pg_restore",
            ["--format=custom", "--exit-on-error", "--single-transaction", "--no-owner", "--no-password", $"--dbname={_owner.Logins.Database}"],
            writeDump, (output, token) => output.CopyToAsync(Stream.Null, token), cancellationToken);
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

/// <summary>The owner login may not drop and create Orvano's database (spec 0092, AC-15: <c>privileges</c>).</summary>
public sealed class RestorePrivilegesException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RestorePrivilegesException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public RestorePrivilegesException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public RestorePrivilegesException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
