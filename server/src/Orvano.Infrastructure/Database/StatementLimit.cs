using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// How long a statement may run, decided by Postgres: the one place that sets <c>statement_timeout</c> together with the
/// command timeout of the statements it bounds. Npgsql stops a command after 30 seconds by default, with an exception
/// that says nothing of a limit, so a longer limit needs its commands made here, where the client waits
/// <see cref="Grace"/> longer than the server and only ends a statement the server never answered.
/// </summary>
/// <param name="Limit">The server's limit for one statement.</param>
public readonly record struct StatementLimit(TimeSpan Limit)
{
    /// <summary>How much longer the client waits than the server runs.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>The limit as a <c>statement_timeout</c> value.</summary>
    public string Setting => ((long)Limit.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether Npgsql stopped a statement because the server did not answer, even after the limit.</summary>
    public static bool IsUnanswered(Exception exception) => exception is NpgsqlException { InnerException: TimeoutException };

    /// <summary>Sets the server's limit: for the transaction when there is one, else for the session.</summary>
    public async Task SetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = Command("SELECT pg_catalog.set_config('statement_timeout', $1, $2)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = Setting, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = transaction is not null, NpgsqlDbType = NpgsqlDbType.Boolean });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A command this limit bounds.</summary>
    public NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction) =>
        new(sql, connection, transaction) { CommandTimeout = (int)Math.Ceiling((Limit + Grace).TotalSeconds) };
}
