using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// What a failed commit proves. When the connection breaks or the wait is cancelled while Postgres commits, the
/// transaction may have gone through, so files its rows name must stay: a sweep that reads the rows removes them if none does.
/// </summary>
public static class CommitFailure
{
    /// <summary>
    /// Whether <paramref name="exception"/>, thrown by a commit, is Postgres's own answer that the transaction rolled back
    /// (a refused deferred constraint, say). A <c>FATAL</c> answer ends the connection and proves nothing.
    /// </summary>
    public static bool ProvesRollback(Exception exception) =>
        exception is PostgresException { InvariantSeverity: "ERROR", SqlState: not PostgresErrorCodes.StatementCompletionUnknown };
}
