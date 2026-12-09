using System.Net.Sockets;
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
}
