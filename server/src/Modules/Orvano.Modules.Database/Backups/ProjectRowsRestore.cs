using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Backups;

/// <summary>
/// <see cref="IProjectRowsRestore"/> (spec 0092, AC-13; spec 0094, AC-21). One transaction on the owner login: hold the
/// project, take the databases lock (so no create or delete slips in), lock every database's schema row in fingerprint
/// order (<c>default</c> first, then by name, as an apply does), check the fingerprint again, <c>session_replication_role
/// = replica</c>, <c>SET LOCAL ROLE</c> to the project's owner role, one <c>TRUNCATE</c> of every table of every schema
/// document, then the statements of <c>pg_restore --data-only</c> with one <c>--schema</c> per database, read line by
/// line as they stream: each <c>COPY ... FROM stdin</c> block through Npgsql's text <c>COPY</c> (only into a database's
/// schema and one of its document's tables) and each <c>setval</c> of a sequence in one of those schemas; its <c>SET</c> lines, its
/// <c>set_config</c> line, its <c>\restrict</c> lines and comments are skipped and any other statement refuses the load.
/// At the end the caller writes its record of the restore as the login itself and commits, so the rows and the record agree.
/// No row value, path or tool output reaches an exception message.
/// </summary>
internal sealed partial class ProjectRowsRestore(NpgsqlDataSource database, OwnerDataSource owner, IProjectDirectory projects, PgTools tools, TimeProvider time)
    : IProjectRowsRestore
{
    private const string Privileges = "privileges";
    private const string SchemaChanged = "schema_changed";
    private const string LoadFailed = "load_failed";
    private const string Timeout = "timeout";
    private const string LockWait = "30s";

    public async Task<IReadOnlyList<string>> TableNamesAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var databases = await SchemaFingerprint.ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [.. databases.SelectMany(d => d.Tables.Select(t => d.Name + "." + t))];
    }

    public async Task<ProjectRowsRestored> RestoreAsync(ProjectId projectId, string fingerprint, string toolsPath,
        Func<Stream, CancellationToken, Task> writeDump, Func<DbConnection, DbTransaction, ProjectRowsRestored, Task> commit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        ArgumentException.ThrowIfNullOrEmpty(toolsPath);
        ArgumentNullException.ThrowIfNull(writeDump);
        ArgumentNullException.ThrowIfNull(commit);
        try
        {
            await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                throw new ProjectRowsRestoreException(LoadFailed, "The project no longer exists, so its rows were not restored.");
            }

            await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await DatabaseStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var databases = await SchemaFingerprint.ReadAsync(connection, transaction, projectId, cancellationToken, time.GetUtcNow()).ConfigureAwait(false);
            var current = await SchemaFingerprint.ComputeAsync(connection, transaction, projectId, databases, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(current, fingerprint, StringComparison.Ordinal))
            {
                throw new ProjectRowsRestoreException(SchemaChanged,
                    "The project's tables changed since the backup (a table, column or constraint was added, dropped or changed), so its rows were not restored.");
            }

            try
            {
                await ExecuteAsync(connection, transaction, "SET LOCAL session_replication_role = replica", cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new ProjectRowsRestoreException(Privileges,
                    "The database login may not set session_replication_role; run GRANT SET ON PARAMETER session_replication_role TO the owner login, then try again.");
            }

            try
            {
                await ExecuteAsync(connection, transaction, "SET LOCAL ROLE " + ProjectSchema.Quote(ProjectSchema.OwnerRole(projectId)), cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new ProjectRowsRestoreException(Privileges,
                    "The database login may not act as the project's owner role; restart Orvano to repair the project's roles, then try again.");
            }

            // Each database's schema and the tables a load may touch in it: nothing outside this map changes.
            var allowed = databases.ToDictionary(d => ProjectSchema.SchemaName(projectId, d.Id), d => d.Tables.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            var targets = databases.SelectMany(d => d.Tables.Select(t => ProjectSchema.Quote(ProjectSchema.SchemaName(projectId, d.Id)) + "." + SqlText.Quote(t))).ToList();
            if (targets.Count > 0)
            {
                // A queued ACCESS EXCLUSIVE lock holds every new query on these tables behind it, so the wait for the
                // project's open writes is short; the admin tries again later. The load after it holds the locks already.
                await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '" + LockWait + "'", cancellationToken).ConfigureAwait(false);
                try
                {
                    await ExecuteAsync(connection, transaction,
                        "TRUNCATE TABLE " + string.Join(", ", targets), cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
                {
                    throw new ProjectRowsRestoreException(Timeout,
                        "The project's tables stayed busy with open writes for " + LockWait + ", so nothing changed. Try again when they are quieter.");
                }

                await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = 0", cancellationToken).ConfigureAwait(false);
            }

            var loader = new Loader(connection, transaction, allowed);
            List<string> arguments = ["--format=custom", "--data-only"];
            arguments.AddRange(allowed.Keys.Order(StringComparer.Ordinal).Select(schema => $"--schema={schema}"));
            arguments.AddRange(["--no-owner", "--no-privileges", "--file=-"]);
            var exit = await tools.RunAsync(toolsPath, "pg_restore", arguments, writeDump, loader.ReadAsync, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                throw new ProjectRowsRestoreException(LoadFailed,
                    string.Create(CultureInfo.InvariantCulture, $"pg_restore could not read the backup's dump (exit code {exit}), so the rows were not restored."));
            }

            await ExecuteAsync(connection, transaction, "SET LOCAL ROLE NONE; SET LOCAL session_replication_role = origin", cancellationToken).ConfigureAwait(false);
            var restored = new ProjectRowsRestored(targets.Count, loader.Rows);
            await commit(connection, transaction, restored).ConfigureAwait(false);
            return restored;
        }
        catch (PostgresException exception)
        {
            throw new ProjectRowsRestoreException(LoadFailed,
                $"Loading the rows failed with SQLSTATE {exception.SqlState}, so everything rolled back and nothing changed.");
        }
        catch (NpgsqlException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProjectRowsRestoreException(LoadFailed,
                $"Loading the rows failed: the database connection broke ({exception.GetType().Name}).");
        }
        catch (IOException)
        {
            // pg_restore stopped reading its input, which it does when it refuses the dump.
            throw new ProjectRowsRestoreException(LoadFailed, "pg_restore could not read the backup's dump, so the rows were not restored.");
        }
        catch (DecoderFallbackException)
        {
            throw new ProjectRowsRestoreException(LoadFailed, "The backup's dump holds text that is not UTF-8, so the rows were not restored.");
        }
        catch (PgToolsMissingException)
        {
            throw new ProjectRowsRestoreException(LoadFailed, "pg_restore could not be started, so the rows were not restored.");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        // No command timeout: the TRUNCATE's wait is bounded by lock_timeout, and the job bounds the whole restore.
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads <c>pg_restore</c>'s script output as it streams and loads what it allows.</summary>
    private sealed class Loader(NpgsqlConnection connection, NpgsqlTransaction transaction, Dictionary<string, HashSet<string>> allowed)
    {
        public long Rows { get; private set; }

        public async Task ReadAsync(Stream output, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (IsSkipped(line))
                {
                    continue;
                }

                if (line.StartsWith("COPY ", StringComparison.Ordinal))
                {
                    await CopyAsync(reader, ParseCopy(line), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (SetvalLine().Match(line) is { Success: true } setval)
                {
                    await SetvalAsync(setval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw Refused("The backup's dump holds a statement a rows restore does not run, so nothing was restored.");
            }
        }

        private static bool IsSkipped(string line)
        {
            if (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal)
                || line.StartsWith(@"\restrict ", StringComparison.Ordinal) || line.StartsWith(@"\unrestrict ", StringComparison.Ordinal)
                || line.StartsWith("SELECT pg_catalog.set_config(", StringComparison.Ordinal))
            {
                return true;
            }

            if (!line.StartsWith("SET ", StringComparison.Ordinal))
            {
                return false;
            }

            // The rows are read as UTF-8, so a dump in another client encoding is refused rather than misread.
            if (line.StartsWith("SET client_encoding", StringComparison.Ordinal)
                && !string.Equals(line, "SET client_encoding = 'UTF8';", StringComparison.Ordinal))
            {
                throw Refused("The backup's dump is not in UTF-8, so nothing was restored.");
            }

            return true;
        }

        private async Task CopyAsync(StreamReader reader, string statement, CancellationToken cancellationToken)
        {
            var writer = (NpgsqlCopyTextWriter)await connection.BeginTextImportAsync(statement, cancellationToken).ConfigureAwait(false);
            var done = false;
            try
            {
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    if (string.Equals(line, @"\.", StringComparison.Ordinal))
                    {
                        done = true;
                        break;
                    }

                    await writer.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await writer.WriteAsync('\n').ConfigureAwait(false);
                    Rows++;
                }

                if (!done)
                {
                    throw Refused("The backup's dump ended inside a table's rows, so nothing was restored.");
                }
            }
            catch
            {
                await writer.CancelAsync().ConfigureAwait(false);
                await writer.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            // Disposing ends the COPY; a row Postgres refuses throws here.
            await writer.DisposeAsync().ConfigureAwait(false);
        }

        private async Task SetvalAsync(Match setval, CancellationToken cancellationToken)
        {
            var sequence = setval.Groups["name"].Value.Replace("''", "'", StringComparison.Ordinal);
            if (!allowed.Keys.Any(schema => sequence.StartsWith(schema + ".", StringComparison.Ordinal)))
            {
                throw Refused("The backup's dump sets a sequence outside the project's schema, so nothing was restored.");
            }

            await using var command = new NpgsqlCommand("SELECT pg_catalog.setval($1::pg_catalog.regclass, $2, $3)", connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = sequence, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = long.Parse(setval.Groups["value"].Value, CultureInfo.InvariantCulture), NpgsqlDbType = NpgsqlDbType.Bigint });
            command.Parameters.Add(new NpgsqlParameter { Value = setval.Groups["called"].Value == "true", NpgsqlDbType = NpgsqlDbType.Boolean });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Parses <c>COPY schema.table (col, ...) FROM stdin;</c> and answers the statement to run, built from the
        /// checked names, never the line itself.
        /// </summary>
        private string ParseCopy(string line)
        {
            var at = "COPY ".Length;
            if (Identifier(line, ref at) is not { } schema || !Expect(line, ref at, ".") || Identifier(line, ref at) is not { } table)
            {
                throw Refused("The backup's dump holds a COPY statement a rows restore does not read, so nothing was restored.");
            }

            if (!allowed.TryGetValue(schema, out var tables) || !tables.Contains(table))
            {
                throw Refused("The backup's dump holds rows of a table that is not one of the project's tables, so nothing was restored.");
            }

            var columns = new List<string>();
            if (Expect(line, ref at, " ("))
            {
                do
                {
                    if (Identifier(line, ref at) is not { } column || !SqlText.IsName(column))
                    {
                        throw Refused("The backup's dump holds a COPY statement a rows restore does not read, so nothing was restored.");
                    }

                    columns.Add(SqlText.Quote(column));
                }
                while (Expect(line, ref at, ", "));

                if (!Expect(line, ref at, ")"))
                {
                    throw Refused("The backup's dump holds a COPY statement a rows restore does not read, so nothing was restored.");
                }
            }

            if (!string.Equals(line[at..], " FROM stdin;", StringComparison.Ordinal))
            {
                throw Refused("The backup's dump holds a COPY statement a rows restore does not read, so nothing was restored.");
            }

            var target = ProjectSchema.Quote(schema) + "." + SqlText.Quote(table);
            return columns.Count == 0 ? $"COPY {target} FROM STDIN" : $"COPY {target} ({string.Join(", ", columns)}) FROM STDIN";
        }

        private static bool Expect(string line, ref int at, string text)
        {
            if (!line.AsSpan(at).StartsWith(text, StringComparison.Ordinal))
            {
                return false;
            }

            at += text.Length;
            return true;
        }

        /// <summary>A bare identifier (<c>[a-z0-9_$]</c>) or a double quoted one with <c>""</c> escapes.</summary>
        private static string? Identifier(string line, ref int at)
        {
            if (at < line.Length && line[at] == '"')
            {
                var name = new StringBuilder();
                for (var i = at + 1; i < line.Length; i++)
                {
                    if (line[i] != '"')
                    {
                        name.Append(line[i]);
                    }
                    else if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        name.Append('"');
                        i++;
                    }
                    else
                    {
                        at = i + 1;
                        return name.Length == 0 ? null : name.ToString();
                    }
                }

                return null;
            }

            var start = at;
            while (at < line.Length && (char.IsAsciiLetterLower(line[at]) || char.IsAsciiDigit(line[at]) || line[at] is '_' or '$'))
            {
                at++;
            }

            return at == start ? null : line[start..at];
        }

        private static ProjectRowsRestoreException Refused(string message) => new(LoadFailed, message);
    }

    [GeneratedRegex(@"^SELECT pg_catalog\.setval\('(?<name>(?:[^']|'')+)', (?<value>-?[0-9]{1,19}), (?<called>true|false)\);\z", RegexOptions.CultureInvariant)]
    private static partial Regex SetvalLine();
}
