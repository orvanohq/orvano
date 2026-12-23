using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// A project's SQL console login, <c>prj_&lt;s&gt;_sql</c> (spec 0039): a login that is a member of no role, holds
/// <c>SELECT</c> on its project's tables and nothing else, and starts every transaction read only. This class makes and
/// repairs it (for the provisioner and the migration applier) and opens its connections (for the console). Only the
/// files in <c>ProjectSqlLoginAllowListTests</c> may name it.
/// </summary>
public sealed partial class ProjectSqlLogin(OwnerDataSource owner, ILogger<ProjectSqlLogin> logger)
{
    /// <summary>The select policy every table carries for the SQL login (AC-2).</summary>
    public const string PolicyName = "orvano_console_read";

    /// <summary>The login's <c>CONNECTION LIMIT</c>, which is also the per project limit on console queries (AC-13).</summary>
    public const int ConnectionLimit = 2;

    /// <summary>The <c>application_name</c> of every console connection.</summary>
    public const string ApplicationName = "orvano-sql";

    /// <summary>
    /// The functions of <c>pg_catalog</c> (as <c>p</c>, a <c>pg_proc</c> row) a console login must not run (spec 0101, AC-2):
    /// they reach past the project's schema to every session of the server. <see cref="DatabaseGrants.ReserveFunctionsAsync"/>
    /// takes them from <c>PUBLIC</c>, and <see cref="OpenAsync"/> refuses a login that still has one.
    /// </summary>
    internal const string ReservedFunctions = """
        p.pronamespace = 'pg_catalog'::pg_catalog.regnamespace
          AND (p.proname ~ '^pg_(try_)?advisory_' OR p.proname IN ('pg_notify', 'pg_logical_emit_message'))
        """;

    private const string Attributes = "LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS";

    private const string HasReservedFunction =
        "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_proc p WHERE " + ReservedFunctions + " AND pg_catalog.has_function_privilege(p.oid, 'EXECUTE'))";

    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("orvano/db/sql-login/v1");

    // The role settings of AC-1, as ALTER ROLE ... SET sends them and as pg_db_role_setting stores them. search_path
    // is added per project.
    private static readonly (string Name, string Value)[] FixedSettings =
    [
        ("default_transaction_read_only", "on"),
        ("statement_timeout", "60s"),
        ("lock_timeout", "3s"),
        ("idle_in_transaction_session_timeout", "60s"),
        ("max_parallel_workers_per_gather", "0"),
        ("work_mem", "16MB"),
        ("hash_mem_multiplier", "1"),
        ("DateStyle", "ISO, MDY"),
        ("IntervalStyle", "postgres"),
        ("TimeZone", "UTC"),
        ("extra_float_digits", "1"),
        ("bytea_output", "hex"),
    ];

    /// <summary>The settings <c>pg_db_role_setting</c> holds for the login when it is right, in any order.</summary>
    public static IReadOnlyList<string> ExpectedSettings(ProjectId project, DatabaseId database) =>
        [.. FixedSettings.Select(s => $"{s.Name}={s.Value}"), $"search_path={ProjectSchema.SchemaName(project, database)}"];

    /// <summary>
    /// Creates the role, with the same attributes as <see cref="EnsureRoleAsync"/>, only when it is missing, and grants
    /// nothing (spec 0092, AC-15 step 3): an instance restore needs it before the dump whose policies name it, while the
    /// project's schema does not exist yet. The repair after the restore runs <see cref="EnsureRoleAsync"/>.
    /// </summary>
    public async Task EnsureRoleExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var role = ProjectSchema.SqlRole(project, database);
        await LockRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
        if (await ReadRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false) is null)
        {
            await ExecuteAsync(connection, transaction, cancellationToken,
                $"CREATE ROLE {ProjectSchema.Quote(role)} {Attributes} CONNECTION LIMIT {ConnectionLimit} VALID UNTIL 'infinity'").ConfigureAwait(false);
            LogCreated(logger, role);
        }
    }

    /// <summary>
    /// Makes the role right (AC-1 and AC-5): creates it without a password when missing, refuses to start when it has an
    /// attribute only a superuser can remove, revokes every membership it has and every membership in it except the
    /// owner login's, rewrites its settings when they differ, and sets its rights on the database and the project's
    /// schema. Runs on the owner connection inside the caller's transaction. Never sends a password.
    /// </summary>
    public async Task EnsureRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var role = ProjectSchema.SqlRole(project, database);
        var quoted = ProjectSchema.Quote(role);
        var schema = ProjectSchema.Quote(ProjectSchema.SchemaName(project, database));
        var catalog = ProjectWall.QuoteIdentifier(owner.Logins.Database);

        await LockRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
        var state = await ReadRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            await ExecuteAsync(connection, transaction, cancellationToken,
                $"CREATE ROLE {quoted} {Attributes} CONNECTION LIMIT {ConnectionLimit} VALID UNTIL 'infinity'").ConfigureAwait(false);
            LogCreated(logger, role);
        }
        else
        {
            if (state.Value.Forbidden is { } attribute)
            {
                throw new DatabaseStartupException($"The project role '{role}' has {attribute}. Remove it by hand (ALTER ROLE as a superuser); the SQL console login must be plain.");
            }

            if (!state.Value.CanLogin || state.Value.Inherit || state.Value.ConnectionLimit != ConnectionLimit || !state.Value.ValidForever)
            {
                await ExecuteAsync(connection, transaction, cancellationToken,
                    $"ALTER ROLE {quoted} LOGIN NOINHERIT CONNECTION LIMIT {ConnectionLimit} VALID UNTIL 'infinity'").ConfigureAwait(false);
            }
        }

        await RevokeMembershipsAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
        await EnsureSettingsAsync(connection, transaction, project, database, role, cancellationToken).ConfigureAwait(false);

        await ExecuteAsync(connection, transaction, cancellationToken,
            $"REVOKE CREATE, TEMPORARY ON DATABASE {catalog} FROM {quoted}",
            $"GRANT CONNECT ON DATABASE {catalog} TO {quoted}",
            $"REVOKE ALL ON SCHEMA public FROM {quoted}",
            $"REVOKE CREATE ON SCHEMA {schema} FROM {quoted}",
            $"GRANT USAGE ON SCHEMA {schema} TO {quoted}").ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the login <c>SELECT</c> on every table of the project and no other right on its tables, sequences and
    /// functions, and puts the <see cref="PolicyName"/> policy right on every table (AC-2 and AC-5). Runs as the
    /// project's <c>owner</c> role, which owns the tables: the migration applier calls it in its bypass transaction, the
    /// provisioner after <c>SET LOCAL ROLE</c>. Set based: one catalog query finds the policies to fix.
    /// </summary>
    public static async Task EnsureTablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        const string FindPolicies = """
            SELECT c.relname
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_catalog.pg_policy p ON p.polrelid = c.oid AND p.polname = $3
            WHERE n.nspname = $1 AND c.relkind IN ('r', 'p')
              AND NOT coalesce(
                    p.polcmd = 'r'
                    AND p.polpermissive
                    AND p.polroles = ARRAY[(SELECT oid FROM pg_catalog.pg_roles WHERE rolname = $2)]::oid[]
                    AND pg_catalog.pg_get_expr(p.polqual, p.polrelid) = 'true'
                    AND p.polwithcheck IS NULL,
                  false)
            ORDER BY c.relname
            """;

        var schemaName = ProjectSchema.SchemaName(project, database);
        var schema = ProjectSchema.Quote(schemaName);
        var role = ProjectSchema.SqlRole(project, database);
        var quoted = ProjectSchema.Quote(role);

        await ExecuteAsync(connection, transaction, cancellationToken,
            $"REVOKE ALL ON ALL TABLES IN SCHEMA {schema} FROM {quoted}",
            $"REVOKE ALL ON ALL SEQUENCES IN SCHEMA {schema} FROM {quoted}",
            $"REVOKE ALL ON ALL FUNCTIONS IN SCHEMA {schema} FROM {quoted}",
            $"GRANT SELECT ON ALL TABLES IN SCHEMA {schema} TO {quoted}").ConfigureAwait(false);

        var tables = new List<string>();
        await using (var find = new NpgsqlCommand(FindPolicies, connection, transaction))
        {
            find.Parameters.Add(Text(schemaName));
            find.Parameters.Add(Text(role));
            find.Parameters.Add(Text(PolicyName));
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            var target = $"{schema}.{ProjectWall.QuoteIdentifier(table)}";
            await ExecuteAsync(connection, transaction, cancellationToken,
                $"DROP POLICY IF EXISTS \"{PolicyName}\" ON {target}",
                $"CREATE POLICY \"{PolicyName}\" ON {target} AS PERMISSIVE FOR SELECT TO {quoted} USING (true)").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs <see cref="EnsureTablesAsync"/> as the project's <c>owner</c> role inside a savepoint with a 5 second lock
    /// timeout, for the repairs (spec 0039, AC-5): <c>CREATE POLICY</c> locks the table, and a table held longer is left
    /// for the next start or apply rather than holding startup. Answers false when it was skipped for a lock.
    /// </summary>
    public static async Task<bool> EnsureTablesAsOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await ExecuteAsync(connection, transaction, cancellationToken,
            "SAVEPOINT orvano_sql_tables",
            "SET LOCAL lock_timeout = '5s'",
            $"SET LOCAL ROLE {ProjectSchema.Quote(ProjectSchema.OwnerRole(project))}").ConfigureAwait(false);
        try
        {
            await EnsureTablesAsync(connection, transaction, project, database, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, cancellationToken,
                "SET LOCAL ROLE NONE",
                "SET LOCAL lock_timeout = DEFAULT",
                "RELEASE SAVEPOINT orvano_sql_tables").ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            await ExecuteAsync(connection, transaction, cancellationToken, "ROLLBACK TO SAVEPOINT orvano_sql_tables", "RELEASE SAVEPOINT orvano_sql_tables").ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Drops one database's SQL login (spec 0094, AC-7 and AC-20) inside the caller's owner transaction: the owner login
    /// holds it for the rest of the transaction to drop what it owns and its grants, then drops it. A missing login is
    /// skipped. Run before the database's schema goes, so its grants on that schema go with it.
    /// </summary>
    public static async Task DropRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, CancellationToken cancellationToken) =>
        await DropRoleAsync(connection, transaction, ProjectSchema.SqlRole(project, database), cancellationToken).ConfigureAwait(false);

    /// <summary>Drops a SQL login found by name, which must be one of <see cref="ProjectSchema"/>'s SQL login shapes.</summary>
    public static async Task DropRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!role.EndsWith("_sql", StringComparison.Ordinal) || !ProjectSchema.IsProjectName(role))
        {
            throw new ArgumentException("Not a SQL console login.", nameof(role));
        }

        await LockRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
        if (await ReadRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false) is null)
        {
            return;
        }

        var quoted = ProjectSchema.Quote(role);
        await ExecuteAsync(connection, transaction, cancellationToken,
            $"GRANT {quoted} TO CURRENT_USER WITH INHERIT TRUE, SET TRUE",
            $"DROP OWNED BY {quoted}",
            $"DROP ROLE {quoted}").ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a fresh, unpooled connection as the project's SQL login (AC-7). The password is set lazily: when Postgres
    /// answers <c>28P01</c>, the password is set through the owner pool that has no logger and the open is tried once
    /// more (AC-14). Throws <see cref="ProjectSqlLoginUnavailableException"/> when the role is missing, the second try
    /// fails or the login can run one of the <see cref="ReservedFunctions"/> (spec 0101, AC-2); any other <see cref="NpgsqlException"/> passes through.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="database">The database whose login opens (spec 0094, AC-17).</param>
    /// <param name="commandTimeout">The connection's <c>Command Timeout</c>: the backstop of AC-11.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    public async Task<ProjectSqlConnection> OpenAsync(ProjectId project, DatabaseId database, TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        var role = ProjectSchema.SqlRole(project, database);
        var password = DerivePassword(role);
        try
        {
            return await TryOpenAsync(role, password, commandTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            await SetPasswordAsync(role, password, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await TryOpenAsync(role, password, commandTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            throw new ProjectSqlLoginUnavailableException($"The SQL login of {project} ({database}) still refused its password after it was set.");
        }
    }

    internal string DerivePassword(string role) => AppLoginCredentials.DerivePassword(owner.Logins.OwnerPassword, role, Salt);

    internal string ConnectionString(string role, string password, TimeSpan commandTimeout)
    {
        // The owner's string with the user and password replaced. Startup options are cleared so nothing in the
        // owner's string can change the role's own settings (AC-1); GSS stays as DatabaseLogins set it.
        var builder = new NpgsqlConnectionStringBuilder(owner.Logins.OwnerConnectionString)
        {
            Username = role,
            Password = password,
            Pooling = false,
            Timeout = 5,
            CommandTimeout = (int)Math.Ceiling(commandTimeout.TotalSeconds),
            MaxAutoPrepare = 0,
            ApplicationName = ApplicationName,
            Enlist = false,
            Multiplexing = false,
            IncludeErrorDetail = false,
            Options = null,
            SearchPath = null,
            Timezone = null,
        };
        return builder.ConnectionString;
    }

    private async Task<ProjectSqlConnection> TryOpenAsync(string role, string password, TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        // No logger factory: Npgsql's command log never sees the caller's text or the password (AC-19).
        var builder = new NpgsqlDataSourceBuilder(ConnectionString(role, password, commandTimeout));
        builder.UseLoggerFactory(NullLoggerFactory.Instance);

        // No catalog load: every value is read as text, so the built in types are enough.
        builder.ConfigureTypeLoading(loading => loading.EnableTypeLoading(false));
        var source = builder.Build();
        NpgsqlConnection? connection = null;
        try
        {
            connection = await source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (var check = new NpgsqlCommand(HasReservedFunction, connection))
            {
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not false)
                {
                    throw new ProjectSqlLoginUnavailableException(
                        "The SQL console is off on this server: its login could still take locks that every project shares, and Orvano's database owner may not change that. "
                        + "A Postgres administrator turns the console on with the one statement on the SQL console docs page.");
                }
            }

            return new ProjectSqlConnection(source, connection);
        }
        catch
        {
            // Disposing the source does not close a connection it gave out.
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The verifier goes into the statement text, so it runs on the quiet pool, and a failure is reported without the
    // original exception, whose details could carry the statement.
    private async Task SetPasswordAsync(string role, string password, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await owner.OpenQuietConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Two ALTER ROLE statements on one role at once can fail with "tuple concurrently updated": runs that set
            // the password together, and the startup repair, take turns.
            await LockRoleAsync(connection, transaction, role, cancellationToken).ConfigureAwait(false);
            await using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = $1", connection, transaction))
            {
                exists.Parameters.Add(Text(role));
                if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                {
                    throw new ProjectSqlLoginUnavailableException($"The SQL login {role} does not exist. Restart Orvano so its startup repair makes it again.");
                }
            }

            var verifier = AppLoginCredentials.NewScramVerifier(password);
            await using var alter = new NpgsqlCommand(
                string.Create(CultureInfo.InvariantCulture, $"ALTER ROLE {ProjectSchema.Quote(role)} PASSWORD '{verifier}' VALID UNTIL 'infinity'"), connection, transaction);
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException exception)
        {
            var code = exception is PostgresException postgres ? postgres.SqlState : "connection";
            throw new ProjectSqlLoginUnavailableException($"Could not set the password of the SQL login {role} ({code}).");
        }

        LogPasswordSet(logger, role);
    }

    // A transaction lock per SQL login, held until the caller's transaction ends.
    private static async Task LockRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(Text("orvano.sql_login:" + role));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<RoleState?> ReadRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, CancellationToken cancellationToken)
    {
        const string Read = """
            SELECT rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls, rolcanlogin, rolinherit,
                   rolconnlimit, rolvaliduntil IS NOT NULL AND rolvaliduntil = 'infinity'::timestamptz
            FROM pg_catalog.pg_roles WHERE rolname = $1
            """;
        await using var command = new NpgsqlCommand(Read, connection, transaction);
        command.Parameters.Add(Text(role));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RoleState(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4),
            reader.GetBoolean(5), reader.GetBoolean(6), reader.GetInt32(7), reader.GetBoolean(8));
    }

    // Every row where the login is the member, and every row where it is the role granted to someone other than the
    // owner login (Postgres 16 and later record the owner login's ADMIN row when it is not a superuser).
    private static async Task RevokeMembershipsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, CancellationToken cancellationToken)
    {
        const string Find = """
            SELECT r.rolname, m.rolname, g.rolname
            FROM pg_catalog.pg_auth_members a
            JOIN pg_catalog.pg_roles r ON r.oid = a.roleid
            JOIN pg_catalog.pg_roles m ON m.oid = a.member
            JOIN pg_catalog.pg_roles g ON g.oid = a.grantor
            WHERE m.rolname = $1 OR (r.rolname = $1 AND m.rolname <> current_user)
            ORDER BY 1, 2, 3
            """;

        var rows = new List<(string Role, string Member, string Grantor)>();
        await using (var find = new NpgsqlCommand(Find, connection, transaction))
        {
            find.Parameters.Add(Text(role));
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        foreach (var (granted, member, grantor) in rows)
        {
            try
            {
                await ExecuteAsync(connection, transaction, cancellationToken,
                    $"REVOKE {ProjectWall.QuoteIdentifier(granted)} FROM {ProjectWall.QuoteIdentifier(member)} GRANTED BY {ProjectWall.QuoteIdentifier(grantor)} CASCADE").ConfigureAwait(false);
            }
            catch (PostgresException exception)
            {
                throw new DatabaseStartupException($"Could not revoke the membership of '{member}' in '{granted}' ({exception.SqlState}: {exception.MessageText}). Revoke it by hand as a superuser; the SQL console login must be a member of nothing and hold no members.");
            }
        }
    }

    private static async Task EnsureSettingsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, DatabaseId database, string role, CancellationToken cancellationToken)
    {
        const string Read = """
            SELECT s.setdatabase = 0, s.setconfig
            FROM pg_catalog.pg_db_role_setting s
            JOIN pg_catalog.pg_roles r ON r.oid = s.setrole
            WHERE r.rolname = $1
              AND s.setdatabase IN (0, (SELECT oid FROM pg_catalog.pg_database WHERE datname = pg_catalog.current_database()))
            """;

        string[]? global = null;
        var inDatabase = false;
        await using (var read = new NpgsqlCommand(Read, connection, transaction))
        {
            read.Parameters.Add(Text(role));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.GetBoolean(0))
                {
                    global = reader.IsDBNull(1) ? [] : reader.GetFieldValue<string[]>(1);
                }
                else
                {
                    inDatabase = true;
                }
            }
        }

        var expected = ExpectedSettings(project, database);
        if (!inDatabase && global is not null && global.Length == expected.Count && global.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
        {
            return;
        }

        var quoted = ProjectSchema.Quote(role);
        var statements = new List<string>
        {
            $"ALTER ROLE {quoted} RESET ALL",
            $"ALTER ROLE {quoted} IN DATABASE {ProjectWall.QuoteIdentifier(connection.Database)} RESET ALL",
            $"ALTER ROLE {quoted} SET search_path = {ProjectSchema.Quote(ProjectSchema.SchemaName(project, database))}",
        };
        statements.AddRange(FixedSettings.Select(s => $"ALTER ROLE {quoted} SET {s.Name} = '{s.Value}'"));
        await ExecuteAsync(connection, transaction, cancellationToken, [.. statements]).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the SQL console login {Login}")]
    private static partial void LogCreated(ILogger logger, string login);

    [LoggerMessage(Level = LogLevel.Information, Message = "Set the password of the SQL console login {Login}")]
    private static partial void LogPasswordSet(ILogger logger, string login);

    private readonly record struct RoleState(bool Super, bool CreateRole, bool CreateDb, bool Replication, bool BypassRls, bool CanLogin, bool Inherit, int ConnectionLimit, bool ValidForever)
    {
        public string? Forbidden =>
            Super ? "SUPERUSER"
            : BypassRls ? "BYPASSRLS"
            : Replication ? "REPLICATION"
            : CreateRole ? "CREATEROLE"
            : CreateDb ? "CREATEDB"
            : null;
    }
}

/// <summary>An open console connection and the data source it came from; disposing closes both.</summary>
public sealed class ProjectSqlConnection : IAsyncDisposable
{
    private readonly NpgsqlDataSource _source;

    internal ProjectSqlConnection(NpgsqlDataSource source, NpgsqlConnection connection)
    {
        _source = source;
        Connection = connection;
    }

    /// <summary>The open connection, as the project's SQL login.</summary>
    public NpgsqlConnection Connection { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync().ConfigureAwait(false);
        await _source.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>The project's SQL login cannot be used: it is missing, or its password could not be set (spec 0039, AC-14).</summary>
public sealed class ProjectSqlLoginUnavailableException : Exception
{
    /// <summary>Makes the exception.</summary>
    public ProjectSqlLoginUnavailableException()
    {
    }

    /// <summary>Makes the exception with a message that names no secret.</summary>
    public ProjectSqlLoginUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Makes the exception with a message and its cause.</summary>
    public ProjectSqlLoginUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
