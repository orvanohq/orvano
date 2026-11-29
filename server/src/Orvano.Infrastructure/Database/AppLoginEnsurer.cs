using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Startup step 2: makes sure the app login exists, is plain, and accepts the derived password (spec 0005, "Ensuring
/// it"). The password is only ever sent as a SCRAM verifier, only when the login is missing or the derived password
/// fails, and only through the owner pool that has no logger.
/// </summary>
internal sealed partial class AppLoginEnsurer(OwnerDataSource owner, ILogger<AppLoginEnsurer> logger)
{
    private const string ReadRole = """
        SELECT rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls, rolcanlogin, rolinherit
        FROM pg_catalog.pg_roles WHERE rolname = $1
        """;

    public async Task EnsureAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var logins = owner.Logins;
        var name = ProjectWall.QuoteIdentifier(logins.AppUser);
        var role = await ReadAsync(connection, logins.AppUser, cancellationToken).ConfigureAwait(false);

        if (role is null)
        {
            await SendWithVerifierAsync($"CREATE ROLE {name} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '{{0}}'", "create the app login", cancellationToken).ConfigureAwait(false);
            LogCreated(logger, logins.AppUser);
        }
        else
        {
            if (role.Value.Forbidden is { } attribute)
            {
                throw new DatabaseStartupException($"The app login '{logins.AppUser}' has {attribute}. Remove it by hand (ALTER ROLE as a superuser); Orvano's app login must be a plain login.");
            }

            if (!role.Value.CanLogin || role.Value.Inherit)
            {
                await using var alter = new NpgsqlCommand($"ALTER ROLE {name} LOGIN NOINHERIT", connection);
                await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                LogAltered(logger, logins.AppUser);
            }
        }

        if (await CanLogInAsync(logins, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await SendWithVerifierAsync($"ALTER ROLE {name} PASSWORD '{{0}}'", "set the app login's password", cancellationToken).ConfigureAwait(false);
        LogPasswordSet(logger, logins.AppUser);

        if (!await CanLogInAsync(logins, cancellationToken).ConfigureAwait(false))
        {
            throw new DatabaseStartupException($"The app login '{logins.AppUser}' still cannot log in after its password was set. Check pg_hba.conf allows scram-sha-256 for it.");
        }
    }

    private static async Task<RoleState?> ReadAsync(NpgsqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadRole, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = name, NpgsqlDbType = NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RoleState(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6));
    }

    // Logs in as the app login with the derived password. Authentication comes before the CONNECT check, so a
    // missing CONNECT right (granted in step 3) still proves the password works.
    private static async Task<bool> CanLogInAsync(DatabaseLogins logins, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(logins.AppConnectionString()) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            return false;
        }
    }

    // The verifier goes into the statement text, so the statement runs on the quiet pool, and a failure is reported
    // without the original exception, whose details could carry the statement.
    private async Task SendWithVerifierAsync(string template, string purpose, CancellationToken cancellationToken)
    {
        var verifier = AppLoginCredentials.NewScramVerifier(owner.Logins.AppPassword);
        try
        {
            await using var connection = await owner.OpenQuietConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, verifier), connection);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception)
        {
            throw new DatabaseStartupException($"Could not {purpose} '{owner.Logins.AppUser}' ({exception.SqlState}: {exception.MessageText}). The owner login needs CREATEROLE.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the app login {Login}")]
    private static partial void LogCreated(ILogger logger, string login);

    [LoggerMessage(Level = LogLevel.Information, Message = "Set LOGIN NOINHERIT on the app login {Login}")]
    private static partial void LogAltered(ILogger logger, string login);

    [LoggerMessage(Level = LogLevel.Information, Message = "Set the password of the app login {Login}")]
    private static partial void LogPasswordSet(ILogger logger, string login);

    private readonly record struct RoleState(bool Super, bool CreateRole, bool CreateDb, bool Replication, bool BypassRls, bool CanLogin, bool Inherit)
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
