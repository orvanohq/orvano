using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Sql;

/// <summary>
/// The audit row of a console query, <c>sql_query.ran</c> (spec 0039, AC-18): written for every run that passed
/// validation except a busy or unavailable answer and a dry run, in its own transaction on the app login, after the
/// connection is closed and before the answer is sent. No outbox event: a read changes no state.
/// </summary>
internal static class SqlAudit
{
    /// <summary>The audit action.</summary>
    public const string Action = "sql_query.ran";

    /// <summary>The SQL text is kept in the row up to this many code points.</summary>
    public const int MaxSqlChars = 2_000;

    /// <summary>
    /// Writes the row with <see cref="CancellationToken.None"/>, so a caller who went away does not skip it. Throws when
    /// the row cannot be written, which answers <c>500</c> and returns no rows (fail closed).
    /// </summary>
    public static async Task WriteAsync(NpgsqlDataSource database, IAuditWriter audit, ITenantContext tenant, ProjectId project, string databaseName, string sql, SqlRun run, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(run);

        var kept = SqlRunner.CodePointCut(sql, MaxSqlChars);
        var diff = AuditDiff.Of(null,
        [
            ("database", databaseName),
            ("sql", sql[..kept]),
            ("sql_truncated", kept < sql.Length),
            ("outcome", run.OutcomeName),
            ("sqlstate", run.SqlState),
            ("row_count", run.Outcome == SqlOutcome.Ok ? run.RowCount : 0),
            ("duration_ms", run.DurationMs),
        ]);

        await using var connection = await database.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction,
            new AuditEntry(Action, "project", project.ToString(), diff, tenant.OrganizationId, project, occurredAt), CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
