using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Database;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Which exceptions mean "the database could not be reached" (shared by the credential stages, spec 0033): a stage
/// answers <c>503</c> <c>service.unavailable</c> for these, never <c>401</c>.
/// </summary>
public static class DatabaseFailures
{
    /// <summary>Whether <paramref name="exception"/> is a connection, socket, timeout or not ready failure.</summary>
    public static bool IsTransient(Exception exception) =>
        exception is NpgsqlException or SocketException or TimeoutException or DatabaseNotReadyException;

    /// <summary>
    /// The level a lookup that failed this way is logged at: <c>Error</c> when Postgres refused the statement for good (a
    /// missing column, a missing right), which waiting does not fix, and <c>Warning</c> for an outage or a stopped query.
    /// </summary>
    public static LogLevel LevelOf(Exception exception) =>
        exception is PostgresException { IsTransient: false } refused && !refused.SqlState.StartsWith("57", StringComparison.Ordinal) ? LogLevel.Error : LogLevel.Warning;
}
